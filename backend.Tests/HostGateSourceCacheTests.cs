using System.Text.Json;
using System.Security.Cryptography;
using AgentStudio.Pipeline;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

[Collection(ProcessEnvironmentSerialCollection.Name)]
public sealed class HostGateSourceCacheTests
{
    [Fact]
    public async Task Failed_verification_destination_preserves_cache_for_ssh_and_pull()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Directory.CreateTempSubdirectory("gate-proof-destination-");
        var previousTemp = Environment.GetEnvironmentVariable("TMPDIR");
        try
        {
            var source = Path.Combine(root.FullName, "source");
            var cache = Path.Combine(root.FullName, "cache", new string('a', 64));
            await Git(root.FullName, ["init", source]);
            await Git(source, ["-c", "user.email=gate@example.invalid", "-c", "user.name=Gate Test",
                "commit", "--allow-empty", "-qm", "subject"]);
            var sha = (await Value(source, ["rev-parse", "HEAD"])).Trim();
            Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
            await Git(root.FullName, ["clone", "--bare", source, cache]);
            await Git(cache, ["update-ref", "refs/heads/gate-cache/" + sha, sha]);
            var blocked = Path.Combine(root.FullName, "blocked");
            File.WriteAllText(blocked, "regular file");

            Environment.SetEnvironmentVariable("TMPDIR", blocked);
            var lines = new List<string>();
            Assert.Equal(0, await RemoteGateWorker.RunAsync("@source-cache-probe:" + sha + ":" + cache, lines.Add));
            Assert.DoesNotContain("CACHE_WARM", lines);
            Assert.True(Directory.Exists(cache));
            Assert.Null(await PullGateDaemon.CacheTipAsync(cache, root.FullName, CancellationToken.None));
            Assert.True(Directory.Exists(cache));

            Environment.SetEnvironmentVariable("TMPDIR", previousTemp);
            Assert.Equal(sha, await PullGateDaemon.CacheTipAsync(cache, root.FullName, CancellationToken.None));
        }
        finally
        {
            Environment.SetEnvironmentVariable("TMPDIR", previousTemp);
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Healthy_sha_miss_keeps_cache_and_receives_only_new_objects()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Path.Combine(Path.GetTempPath(), "gate-incremental-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "source");
            var cache = Path.Combine(root, "cache", new string('a', 64));
            var storeRoot = Path.Combine(root, "store");
            await Git(root, ["init", source]);
            await Git(source, ["config", "user.email", "gate@example.invalid"]);
            await Git(source, ["config", "user.name", "Gate Test"]);
            File.WriteAllBytes(Path.Combine(source, "base.bin"), RandomNumberGenerator.GetBytes(1024 * 1024));
            await Git(source, ["add", "."]);
            await Git(source, ["commit", "-qm", "base"]);
            var baseSha = (await Value(source, ["rev-parse", "HEAD"])).Trim();
            Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
            await Git(root, ["clone", "--bare", "--no-hardlinks", source, cache]);
            await Git(cache, ["update-ref", "refs/heads/gate-cache/" + baseSha, baseSha]);
            var unrelated = (await Value(source, ["commit-tree", baseSha + "^{tree}", "-m", "unrelated"])).Trim();
            await Git(source, ["branch", "unrelated", unrelated]);
            await Git(cache, ["fetch", source, "refs/heads/unrelated:refs/heads/unrelated"]);
            File.WriteAllText(Path.Combine(source, "change.txt"), "small candidate");
            await Git(source, ["add", "."]);
            await Git(source, ["commit", "-qm", "candidate"]);
            var sha = (await Value(source, ["rev-parse", "HEAD"])).Trim();
            Assert.Equal(PullGateDaemon.GateSourceCacheState.HealthyWithoutSubject,
                await PullGateDaemon.InspectCacheAsync(cache, sha, root, CancellationToken.None));
            Assert.Equal(baseSha, await PullGateDaemon.CacheTipAsync(cache, root, CancellationToken.None));

            await Git(source, ["branch", "gate-subject", sha]);
            var bundle = Path.Combine(root, "full.bundle");
            await Git(source, ["bundle", "create", bundle, "refs/heads/gate-subject"]);
            var runId = Guid.NewGuid().ToString("N");
            var digest = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(bundle)));
            var invocation = new RemoteGateInvocation(1, runId, digest,
                new BuildTestGateRequest("source.git", sha, "incremental"), null, null,
                PostStepMode.Fail, 60, 120);
            var clock = new FakeTimeProvider();
            var store = new PullGateStore(storeRoot, clock);
            store.Register("gate-1", "Gate");
            store.Enqueue(invocation, bundle);
            var lease = store.Claim("gate-1")!.Lease;
            var (thin, thinDigest) = await store.BundleForLeaseAsync("gate-1", runId, lease,
                baseSha, CancellationToken.None);
            Assert.True(new FileInfo(thin).Length < new FileInfo(bundle).Length / 10);
            Assert.Equal(thinDigest, Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(thin))));
            var attempt = Path.Combine(root, "attempt.git");
            await Git(root, ["clone", "--bare", cache, attempt]);
            await Git(attempt, ["fetch", thin, "refs/heads/gate-subject:refs/heads/gate-subject"]);
            await Git(attempt, ["fsck", "--full", "--no-reflogs", "--no-progress"]);
            Assert.Equal(sha, (await Value(attempt, ["rev-parse", "refs/heads/gate-subject"])).Trim());
            var run = Path.Combine(root, runId);
            Directory.CreateDirectory(run);
            File.Copy(thin, Path.Combine(run, "source.bundle"));
            var workerInvocation = invocation with
            {
                CachePath = cache,
                TransferBundleSha256 = thinDigest,
                Request = invocation.Request with { RequiredTestLevel = TestExecutionLevels.BuildOnly },
                Profile = new BuildProfile { BuildCmds = [$"! git cat-file -e {unrelated} 2>/dev/null"] },
            };
            var requestPath = Path.Combine(run, "request.json");
            await File.WriteAllTextAsync(requestPath,
                JsonSerializer.Serialize(workerInvocation, RemoteBuildTestGateRunner.Json));
            Assert.Equal(0, await RemoteGateWorker.RunAsync(requestPath,
                runnerFactory: logger => CreateRunner(logger, root)));
            var response = JsonSerializer.Deserialize<RemoteGateResponse>(
                await File.ReadAllTextAsync(Path.Combine(run, "response.json")),
                RemoteBuildTestGateRunner.Json)!;
            Assert.True(response.Result.Verdict == BuildTestGateVerdict.Ok,
                response.Result.Reason + "\n" + response.Result.Output);
            Assert.Equal(0, Assert.Single(response.Result.Processes).ExitCode);
            Assert.Equal(sha, response.Result.TestedSha);
            Assert.Equal(digest, response.BundleSha256);
            Assert.All(new[] { "sourceLockWait", "sourceValidation", "sourceCopyImport", "sourceCheckout" },
                stage => Assert.True(response.Result.StageDurationsMs.ContainsKey(stage), stage));
            Assert.True(await PullGateDaemon.CacheHasSubjectAsync(cache, sha, root, CancellationToken.None));
            Assert.True(Directory.Exists(cache));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Cache_sweep_evicts_oldest_entry_and_keeps_active_entry()
    {
        var root = Path.Combine(Path.GetTempPath(), "gate-cache-sweep-" + Guid.NewGuid().ToString("N"));
        var clock = new FakeTimeProvider();
        Directory.CreateDirectory(root);
        try
        {
            var entries = Enumerable.Range(0, 9).Select(index => Path.Combine(root,
                index.ToString("x64"))).ToArray();
            for (var index = 0; index < entries.Length; index++)
            {
                Directory.CreateDirectory(entries[index]);
                File.WriteAllText(Path.Combine(entries[index], "object"), "cache");
                Directory.SetLastWriteTimeUtc(entries[index], clock.GetUtcNow().UtcDateTime.AddMinutes(index));
            }
            GateSourceCacheRetention.Sweep(root, entries[8], clock.GetUtcNow().UtcDateTime.AddHours(1));
            Assert.False(Directory.Exists(entries[0]));
            Assert.True(Directory.Exists(entries[8]));
            Assert.Equal(8, Directory.EnumerateDirectories(root).Count());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Warm_cache_runs_exact_commit_without_bundle_and_rejects_corruption()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Path.Combine(Path.GetTempPath(), "gate-source-cache-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "source");
            var cache = Path.Combine(root, "cache", new string('a', 64));
            var runId = Guid.NewGuid().ToString("N");
            var run = Path.Combine(root, runId);
            Directory.CreateDirectory(run);
            await Git(root, ["init", source]);
            await Git(source, ["config", "user.email", "gate@example.invalid"]);
            await Git(source, ["config", "user.name", "Gate Test"]);
            File.WriteAllText(Path.Combine(source, "subject.txt"), "exact subject");
            await Git(source, ["add", "."]);
            await Git(source, ["commit", "-qm", "subject"]);
            var ancestorBlob = (await Value(source, ["rev-parse", "HEAD:subject.txt"])).Trim();
            File.WriteAllText(Path.Combine(source, "subject.txt"), "current checkout");
            await Git(source, ["commit", "-qam", "candidate"]);
            var sha = (await Value(source, ["rev-parse", "HEAD"])).Trim();
            Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
            await Git(root, ["clone", "--bare", "--no-hardlinks", source, cache]);
            Assert.True(await PullGateDaemon.CacheHasSubjectAsync(cache, sha, root, CancellationToken.None));
            var proof = Path.Combine(cache, "source-verified", sha);
            File.SetLastWriteTimeUtc(proof, DateTime.UnixEpoch.AddDays(1));
            Assert.True(await PullGateDaemon.CacheHasSubjectAsync(cache, sha, root, CancellationToken.None));
            Assert.Equal(DateTime.UnixEpoch.AddDays(1), File.GetLastWriteTimeUtc(proof));

            var request = new BuildTestGateRequest("source.git", sha, "warm-cache")
            {
                SubjectRef = "refs/heads/gate-subject",
                InfrastructureTimeout = TimeSpan.FromSeconds(30),
                RequiredTestLevel = TestExecutionLevels.BuildOnly,
            };
            var invocation = new RemoteGateInvocation(1, runId, new string('0', 64), request,
                null, new BuildProfile { BuildCmds = ["true"] }, PostStepMode.Fail, 60, 120)
            { CachePath = cache, SourceFromCache = true };
            var requestPath = Path.Combine(run, "request.json");
            await File.WriteAllTextAsync(requestPath,
                JsonSerializer.Serialize(invocation, RemoteBuildTestGateRunner.Json));
            Assert.Equal(0, await RemoteGateWorker.RunAsync(requestPath,
                runnerFactory: logger => CreateRunner(logger, root)));
            var response = JsonSerializer.Deserialize<RemoteGateResponse>(
                await File.ReadAllTextAsync(Path.Combine(run, "response.json")),
                RemoteBuildTestGateRunner.Json)!;
            Assert.True(response.Result.Verdict == BuildTestGateVerdict.Ok,
                response.Result.Reason + "\n" + response.Result.Output);
            Assert.Equal(0, Assert.Single(response.Result.Processes).ExitCode);
            Assert.Equal(sha, response.Result.TestedSha);
            Assert.False(File.Exists(Path.Combine(run, "source.bundle")));

            // A warm hit must not survive loss of a historical blob which a
            // successful checkout of HEAD would never read.
            var objectFile = Path.Combine(cache, "objects", ancestorBlob[..2], ancestorBlob[2..]);
            File.Delete(objectFile);
            Assert.Equal(PullGateDaemon.GateSourceCacheState.Corrupt,
                await PullGateDaemon.InspectCacheAsync(cache, sha, root, CancellationToken.None));
            var startedExecution = false;
            Assert.Equal(0, await RemoteGateWorker.RunAsync(requestPath,
                runnerFactory: _ =>
                {
                    startedExecution = true;
                    throw new InvalidOperationException("Incomplete source reached execution.");
                }));
            var rejected = JsonSerializer.Deserialize<RemoteGateResponse>(
                await File.ReadAllTextAsync(Path.Combine(run, "response.json")),
                RemoteBuildTestGateRunner.Json)!;
            Assert.Equal(BuildTestGateVerdict.Fail, rejected.Result.Verdict);
            Assert.Null(rejected.Result.TestedSha);
            Assert.False(startedExecution);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task Ssh_cache_probe_waits_for_the_worker_cache_lease()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Directory.CreateTempSubdirectory("gate-probe-test-");
        try
        {
            var cache = Path.Combine(root.FullName, "cache", new string('a', 64));
            var lines = new List<string>();
            Task<int> probe;
            await using (await GateSourceCacheRetention.LockAsync(cache + ".lock", CancellationToken.None))
            {
                probe = RemoteGateWorker.RunAsync("@source-cache-probe:" + new string('b', 40) + ":" + cache, lines.Add);
                Assert.False(probe.IsCompleted);
            }
            Assert.Equal(0, await probe.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Contains(lines, line => line.StartsWith("CACHE_WAIT_MS ", StringComparison.Ordinal));
            Assert.Contains(lines, line => line.StartsWith("CACHE_VALIDATION_MS ", StringComparison.Ordinal));
            Assert.DoesNotContain("CACHE_WARM", lines);
            Assert.False(Directory.Exists(cache));
        }
        finally { root.Delete(recursive: true); }
    }

    private static BuildTestGateRunner CreateRunner(ILogger<BuildTestGateRunner> logger, string root)
        => new(logger, BuildTestMachineGateMode.BypassForHermeticTest, Path.Combine(root, "preparation-cache"))
        {
            // Exercise the real stage with fixture-owned admission and no host cgroup readings.
            HostMemory = new GateHostMemory(Path.Combine(root, "memory"), 4 * GateHostMemory.GiB, [], _ => []),
        };

    private static Task Git(string cwd, IReadOnlyList<string> args)
        => RemoteGateProcess.RunAsync("git", args, cwd, TimeSpan.FromSeconds(30), CancellationToken.None);

    private static async Task<string> Value(string cwd, IReadOnlyList<string> args)
    {
        var lines = new List<string>();
        await RemoteGateProcess.RunAsync("git", args, cwd, TimeSpan.FromSeconds(30),
            CancellationToken.None, lines.Add);
        return string.Join('\n', lines);
    }
}
