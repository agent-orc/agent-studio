using System.Security.Cryptography;
using System.Text;
using AgentRunner;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Xunit.Abstractions;

namespace AgentRunner.Tests;

[Collection(ProcessEnvironmentCollection.Name)]
public sealed class HostSourceObjectCacheTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Materializes_with_home_that_has_no_local_directory()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), "empty-home-cache-test-" + Guid.NewGuid().ToString("N"));
        var home = Path.Combine(root, "home");
        var previousHome = Environment.GetEnvironmentVariable("HOME");
        var previousXdg = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
        Directory.CreateDirectory(home);
        try
        {
            var origin = Path.Combine(root, "origin");
            await Git(root, ["init", origin]);
            await Git(origin, ["config", "user.email", "cache@example.invalid"]);
            await Git(origin, ["config", "user.name", "Cache Test"]);
            File.WriteAllText(Path.Combine(origin, "source.txt"), "from an empty home");
            await Git(origin, ["add", "."]);
            await Git(origin, ["commit", "-qm", "source"]);
            var sha = (await Git(origin, ["rev-parse", "HEAD"])).StdOut.Trim();
            Environment.SetEnvironmentVariable("HOME", home);
            Environment.SetEnvironmentVariable("XDG_CACHE_HOME", null);
            Assert.False(Directory.Exists(Path.Combine(home, ".local")));
            var cacheRoot = HostSourceObjectCache.EnsureRoot();
            Assert.Equal(Path.Combine(home, ".cache", "agentstudio", "source", "cache"), cacheRoot);
            Assert.True(Path.IsPathFullyQualified(cacheRoot));
            var clock = new FakeTimeProvider();
            Task<ProcessResult> Run(string cwd, IReadOnlyList<string> args,
                bool _, CancellationToken ct) => ProcessRunner.RunAsync("git", args, cwd, ct: ct);
            var destination = Path.Combine(root, "review", "repository");
            await HostSourceObjectCache.MaterializeAsync(origin, sha, sha, destination,
                Run, () => clock.GetUtcNow().UtcDateTime, CancellationToken.None);
            Assert.Equal("from an empty home", File.ReadAllText(Path.Combine(destination, "source.txt")));
            Assert.False(Directory.Exists(Path.Combine(home, ".local")));
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOME", previousHome);
            Environment.SetEnvironmentVariable("XDG_CACHE_HOME", previousXdg);
            await HostSourceCacheMaintenance.StopAsync(Path.Combine(home, ".cache", "agentstudio", "source", "cache"));
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Refuses_a_relative_or_uncreatable_cache_root()
    {
        var relative = Assert.Throws<InvalidOperationException>(() =>
            HostSourceObjectCache.EnsureRoot("agentstudio/source/cache"));
        Assert.Contains("must be absolute", relative.Message, StringComparison.Ordinal);

        var root = Path.Combine(Path.GetTempPath(), "cache-root-file-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(root, "file");
        try
        {
            var uncreatable = Assert.Throws<InvalidOperationException>(() =>
                HostSourceObjectCache.EnsureRoot(Path.Combine(root, "cache")));
            Assert.Contains(root, uncreatable.Message, StringComparison.Ordinal);
        }
        finally { File.Delete(root); }
    }

    [Fact]
    public async Task Bundle_only_subject_downloads_once_and_checks_digest()
    {
        var root = Path.Combine(Path.GetTempPath(), "bundle-cache-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var origin = Path.Combine(root, "origin");
            await Git(root, ["init", origin]);
            await Git(origin, ["config", "user.email", "cache@example.invalid"]);
            await Git(origin, ["config", "user.name", "Cache Test"]);
            File.WriteAllText(Path.Combine(origin, "source.txt"), "bundled");
            await Git(origin, ["add", "."]);
            await Git(origin, ["commit", "-qm", "source"]);
            var sha = (await Git(origin, ["rev-parse", "HEAD"])).StdOut.Trim();
            await Git(origin, ["branch", "source"]);
            var bundle = Path.Combine(root, "source.bundle");
            await Git(origin, ["bundle", "create", bundle, "refs/heads/source"]);
            var content = await File.ReadAllBytesAsync(bundle);
            var digest = Convert.ToHexStringLower(SHA256.HashData(content));
            var clock = new FakeTimeProvider();
            var downloads = 0;
            Task<byte[]> Download(CancellationToken _)
            {
                downloads++;
                return Task.FromResult(content);
            }
            Task<ProcessResult> Run(string cwd, IReadOnlyList<string> args,
                bool _, CancellationToken ct) => ProcessRunner.RunAsync("git", args, cwd, ct: ct);
            var cacheRoot = Path.Combine(root, "cache");
            await HostSourceObjectCache.MaterializeBundleAsync(digest, sha,
                Path.Combine(root, "first"), Download, Run,
                () => clock.GetUtcNow().UtcDateTime, CancellationToken.None, cacheRoot: cacheRoot);
            var warm = await HostSourceObjectCache.MaterializeBundleAsync(digest, sha,
                Path.Combine(root, "second"), Download, Run,
                () => clock.GetUtcNow().UtcDateTime, CancellationToken.None, cacheRoot: cacheRoot);
            Assert.Equal(1, downloads);
            Assert.Equal(0, warm.Bytes);
            Assert.Equal("bundled", File.ReadAllText(Path.Combine(root, "second", "source.txt")));
            await Assert.ThrowsAsync<ReviewInfrastructureException>(() =>
                HostSourceObjectCache.MaterializeBundleAsync(new string('0', 64), sha,
                    Path.Combine(root, "invalid"), Download, Run,
                    () => clock.GetUtcNow().UtcDateTime, CancellationToken.None,
                    cacheRoot: Path.Combine(root, "bad-cache")));
        }
        finally
        {
            await HostSourceCacheMaintenance.StopAsync(Path.Combine(root, "cache"));
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Failed_destination_does_not_replace_the_verified_cache()
    {
        using var root = new CacheFixture();
        var sha = await root.CreateSubjectAsync();
        await root.MaterializeAsync(sha, Path.Combine(root.Root, "first"));
        await HostSourceCacheMaintenance.WaitAsync(Path.GetDirectoryName(root.Cache)!);
        var proof = Path.Combine(root.Cache, "source-verified", sha);
        var originalProof = File.ReadAllText(proof);
        var blocked = Path.Combine(root.Root, "blocked");
        File.WriteAllText(blocked, "regular file");

        await Assert.ThrowsAsync<ReviewInfrastructureException>(() =>
            root.MaterializeAsync(sha, Path.Combine(blocked, "attempt")));

        Assert.Equal(originalProof, File.ReadAllText(proof));
        Assert.Equal(1, root.Fetches);
        var retry = await root.MaterializeAsync(sha, Path.Combine(root.Root, "retry"));
        Assert.Equal(0, retry.Bytes);
    }

    [Fact]
    public async Task Entry_with_head_but_no_object_store_is_recreated()
    {
        using var root = new CacheFixture();
        var sha = await root.CreateSubjectAsync();
        await Git(root.Root, ["init", "--bare", root.Cache]);
        Directory.Delete(Path.Combine(root.Cache, "objects"), recursive: true);
        Assert.True(File.Exists(Path.Combine(root.Cache, "HEAD")));
        Assert.False(Directory.Exists(Path.Combine(root.Cache, "source-verified")));

        var destination = Path.Combine(root.Root, "attempt");
        await root.MaterializeAsync(sha, destination);

        Assert.Equal("cache subject", File.ReadAllText(Path.Combine(destination, "source.txt")));
        Assert.Equal(1, root.Fetches);
    }

    [Fact]
    public async Task Warm_commit_is_reused_sparsely_and_corruption_is_refetched()
    {
        var root = Path.Combine(Path.GetTempPath(), "source-cache-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var origin = Path.Combine(root, "origin");
            var cacheRoot = Path.Combine(root, "cache");
            await Git(root, ["init", origin]);
            await Git(origin, ["config", "user.email", "cache@example.invalid"]);
            await Git(origin, ["config", "user.name", "Cache Test"]);
            Directory.CreateDirectory(Path.Combine(origin, "keep"));
            Directory.CreateDirectory(Path.Combine(origin, "skip"));
            File.WriteAllText(Path.Combine(origin, "keep", "a.txt"), "wanted");
            File.WriteAllText(Path.Combine(origin, "skip", "b.txt"), "not in checkout");
            await Git(origin, ["add", "."]);
            await Git(origin, ["commit", "-qm", "source"]);
            var sha = (await Git(origin, ["rev-parse", "HEAD"])).StdOut.Trim();
            var unrequestedBlob = (await Git(origin, ["rev-parse", "HEAD:skip/b.txt"])).StdOut.Trim();
            var unrelated = (await Git(origin, ["commit-tree", "HEAD^{tree}", "-m", "unrelated"])).StdOut.Trim();
            await Git(origin, ["branch", "unrelated", unrelated]);
            var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(origin)));
            var cache = Path.Combine(cacheRoot, key);
            var clock = new FakeTimeProvider();
            var fetches = 0;
            var validations = 0;
            var damageChecks = 0;
            async Task<ProcessResult> Run(string cwd, IReadOnlyList<string> args,
                bool _, CancellationToken ct)
            {
                if (args.Contains("fetch")) fetches++;
                if (args.Contains("fsck")) damageChecks++;
                if (args.Contains("fetch.fsckObjects=true")) validations++;
                return await ProcessRunner.RunAsync("git", args, cwd, ct: ct);
            }

            var first = Path.Combine(root, "first");
            await HostSourceObjectCache.MaterializeAsync(origin, sha, sha, first,
                Run, () => clock.GetUtcNow().UtcDateTime, CancellationToken.None, ["keep"], cacheRoot);
            Assert.Equal("wanted", File.ReadAllText(Path.Combine(first, "keep", "a.txt")));
            Assert.False(File.Exists(Path.Combine(first, "skip", "b.txt")));
            Assert.Equal(1, fetches);
            Assert.Equal(1, validations);
            await HostSourceCacheMaintenance.WaitAsync(cacheRoot);
            await Git(cache, ["fetch", origin, "refs/heads/unrelated:refs/heads/unrelated"]);

            var second = Path.Combine(root, "second");
            var warm = await HostSourceObjectCache.MaterializeAsync(origin, sha, sha, second,
                Run, () => clock.GetUtcNow().UtcDateTime, CancellationToken.None, ["keep"], cacheRoot);
            Assert.Equal(0, warm.Bytes);
            Assert.Equal(1, fetches);
            Assert.Equal(2, validations);
            var unrelatedInAttempt = await ProcessRunner.RunAsync("git", ["cat-file", "-e", unrelated], second);
            Assert.False(unrelatedInAttempt.Success);
            var warmSeconds = new List<double> { warm.Ready.TotalSeconds };
            for (var index = 0; index < 4; index++)
            {
                var sample = await HostSourceObjectCache.MaterializeAsync(origin, sha, sha,
                    Path.Combine(root, "warm-" + index), Run,
                    () => clock.GetUtcNow().UtcDateTime, CancellationToken.None, ["keep"], cacheRoot);
                Assert.Equal(0, sample.Bytes);
                warmSeconds.Add(sample.Ready.TotalSeconds);
            }
            Assert.Equal(1, fetches);
            Assert.Equal(2, validations);
            Assert.Equal(0, damageChecks);
            output.WriteLine($"Warm source median bytes=0 ready_seconds={warmSeconds.Order().ElementAt(2):F3} samples=5");

            await HostSourceCacheMaintenanceTests.DamagePackedObjectAsync(cache, unrequestedBlob);

            var third = Path.Combine(root, "third");
            await HostSourceObjectCache.MaterializeAsync(origin, sha, sha, third,
                Run, () => clock.GetUtcNow().UtcDateTime, CancellationToken.None, ["keep"], cacheRoot);
            Assert.Equal(2, fetches);
            Assert.Equal(1, damageChecks);
            Assert.Equal("wanted", File.ReadAllText(Path.Combine(third, "keep", "a.txt")));
            await HostSourceCacheMaintenance.WaitAsync(cacheRoot);
            Directory.Delete(cache, recursive: true);
            Assert.Equal(unrequestedBlob, (await Git(second, ["rev-parse", "HEAD:skip/b.txt"])).StdOut.Trim());
            Assert.Equal("not in checkout", (await Git(second, ["show", "HEAD:skip/b.txt"])).StdOut.Trim());
        }
        finally
        {
            await HostSourceCacheMaintenance.StopAsync(Path.Combine(root, "cache"));
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<ProcessResult> Git(string cwd, IReadOnlyList<string> args)
    {
        var result = await ProcessRunner.RunAsync("git", args, cwd);
        Assert.True(result.Success, result.StdErr);
        return result;
    }

    private sealed class CacheFixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("runner-source-repair-");
        private readonly FakeTimeProvider _clock = new();
        public string Root => _root.FullName;
        private string Origin => Path.Combine(Root, "origin");
        private string CacheRoot => Path.Combine(Root, "cache");
        public string Cache => Path.Combine(CacheRoot,
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Origin))));
        public int Fetches { get; private set; }

        public async Task<string> CreateSubjectAsync()
        {
            Directory.CreateDirectory(CacheRoot);
            await Git(Root, ["init", Origin]);
            await Git(Origin, ["config", "user.email", "cache@example.invalid"]);
            await Git(Origin, ["config", "user.name", "Cache Test"]);
            File.WriteAllText(Path.Combine(Origin, "source.txt"), "cache subject");
            await Git(Origin, ["add", "."]);
            await Git(Origin, ["commit", "-qm", "source"]);
            return (await Git(Origin, ["rev-parse", "HEAD"])).StdOut.Trim();
        }

        public Task<(long Bytes, TimeSpan Ready)> MaterializeAsync(string sha, string destination)
            => HostSourceObjectCache.MaterializeAsync(Origin, sha, sha, destination, Run,
                () => _clock.GetUtcNow().UtcDateTime, CancellationToken.None, cacheRoot: CacheRoot);

        private Task<ProcessResult> Run(string cwd, IReadOnlyList<string> args, bool credentialed, CancellationToken ct)
        {
            if (credentialed) Fetches++;
            return ProcessRunner.RunAsync("git", args, cwd, ct: ct);
        }

        public void Dispose()
        {
            HostSourceCacheMaintenance.StopAsync(CacheRoot).GetAwaiter().GetResult();
            _root.Delete(recursive: true);
        }
    }
}
