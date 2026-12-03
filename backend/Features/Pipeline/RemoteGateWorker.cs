using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Pipeline;

/// <summary>
/// Explicit Linux-only gate CLI. It exits before the API host and its background
/// services are created. No listener or task-workspace authority is started.
/// </summary>
public static class RemoteGateWorker
{
    internal static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan HeartbeatPollInterval = TimeSpan.FromSeconds(2);

    public static async Task<int> RunAsync(string requestPath,
        Action<string>? progress = null, CancellationToken shutdown = default,
        Func<ILogger<BuildTestGateRunner>, BuildTestGateRunner>? runnerFactory = null,
        IHostFilesystemProbe? diskProbe = null, GateHostCacheRoots? cacheRoots = null)
    {
        if (!OperatingSystem.IsLinux())
        {
            Console.Error.WriteLine("The remote gate worker requires Linux; local backend execution is disabled.");
            return 2;
        }
        requestPath = Path.GetFullPath(requestPath);
        var directory = Path.GetDirectoryName(requestPath)!;
        if (Path.GetFileName(requestPath) != "request.json"
            || !Regex.IsMatch(Path.GetFileName(directory), "^[0-9a-f]{32}$")
            || new FileInfo(requestPath).Length > 2 * 1024 * 1024)
            throw new InvalidDataException("Remote gate request path or size is invalid.");
        var invocation = JsonSerializer.Deserialize<RemoteGateInvocation>(
            await File.ReadAllTextAsync(requestPath), RemoteBuildTestGateRunner.Json)
            ?? throw new InvalidDataException("Remote gate invocation is empty.");
        Validate(invocation, Path.GetFileName(directory));
        WarnIfOversubscribed(invocation.GateSlots, invocation.ProcessorCount);
        var warmIntegration = invocation.Request.IntegrationPriority && !invocation.Request.StackedIntegration
            && invocation.CachePath is not null;
        var repository = warmIntegration ? invocation.CachePath + ".integration.git" : Path.Combine(directory, "source.git");
        var bundle = Path.Combine(directory, "source.bundle");
        var artifactDirectory = Path.Combine(directory, "artifacts");
        var sourceTimer = Stopwatch.StartNew();
        var bareReady = TimeSpan.Zero;
        var acquiredAt = TimeSpan.Zero;
        var sourceLockWaitMs = 0L;
        Directory.CreateDirectory(artifactDirectory);
        var slotHeld = 0;
        var request = invocation.Request with
        {
            RepositoryPath = repository,
            WarmIntegrationWorkspace = warmIntegration,
            SubjectRef = "refs/heads/gate-subject",
            JobFolderPath = null,
            WatchPath = null,
            ToolchainIdentity = null,
            OnMachineGateWaiting = null,
            OnMachineGateSlotWaiting = (busy, total) =>
                Report($"REMOTE_GATE_WAITING {invocation.RunId} {busy}/{total}"),
            OnMachineGateSlotAcquired = (slot, total) =>
            {
                Interlocked.Exchange(ref slotHeld, 1);
                Report($"REMOTE_GATE_SLOT {invocation.RunId} {slot}/{total}");
            },
            OnMachineGateAcquired = () =>
            {
                acquiredAt = sourceTimer.Elapsed;
                Report("REMOTE_GATE_ACQUIRED " + invocation.RunId);
            },
            OnSourceReady = () => Report($"REMOTE_GATE_SOURCE_READY {invocation.RunId} "
                + Math.Max(0, (acquiredAt == TimeSpan.Zero ? sourceTimer.Elapsed
                        : bareReady + sourceTimer.Elapsed - acquiredAt).TotalMilliseconds)
                    .ToString("F0", System.Globalization.CultureInfo.InvariantCulture)),
            GateSlots = invocation.GateSlots,
        };
        void Report(string line)
        {
            Console.WriteLine(line);
            progress?.Invoke(line);
        }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        lifetime.CancelAfter(TimeSpan.FromSeconds(invocation.OverallTimeoutSeconds));
        using var cancelWatcher = new CancellationTokenSource();
        var shutdownRequested = 0;
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            Interlocked.Exchange(ref shutdownRequested, 1);
            lifetime.Cancel();
        });
        using var hangup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, context =>
        {
            context.Cancel = true;
            Interlocked.Exchange(ref shutdownRequested, 1);
            lifetime.Cancel();
        });
        var watch = WatchCancellationAsync(directory, invocation.InstallationId, lifetime, cancelWatcher.Token,
            TimeProvider.System);
        using var logging = LoggerFactory.Create(builder => builder.AddSimpleConsole());
        var logger = logging.CreateLogger<RemoteGateWorkerLog>();
        // AGT-3866: the gate host cleans its own caches and names a full disk.
        var roots = cacheRoots ?? GateHostCacheRoots.ForThisHost();
        PruneHostCaches(roots, invocation, logger);
        var probe = diskProbe ?? HostFilesystemProbes.Default;
        var diskPaths = new[] { ("gate run", directory), ("gate workspaces", roots.GateWorkspaces) };
        var diskAtStart = HostDiskPressurePolicy.Decide(probe.Measure(diskPaths), new HostDiskPressureThresholds());
        BuildTestGateResult result;
        var sessionLost = false;
        var cleanupFailed = false;
        FileStream? cacheLease = null;
        FileStream? integrationLease = null;
        try
        {
            if (warmIntegration)
            {
                var wait = Stopwatch.StartNew();
                integrationLease = await GateSourceCacheRetention.LockAsync(repository + ".lock", lifetime.Token);
                sourceLockWaitMs += wait.ElapsedMilliseconds;
            }
            if (!invocation.SourceFromCache)
            {
                await using var source = File.OpenRead(bundle);
                var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(source, lifetime.Token));
                if (!string.Equals(actual, invocation.TransferBundleSha256 ?? invocation.BundleSha256,
                    StringComparison.Ordinal))
                    throw new InvalidDataException("Remote gate source bundle digest mismatch.");
            }
            // Ordinary gates get a private clone; integration retains a mirror under
            // its process lease. Both advertise only the exact candidate and
            // BuildTestGateRunner independently proves HEAD.
            if (invocation.CachePath is { } cache)
            {
                if (invocation.SourceCacheKey is null)
                {
                    var wait = Stopwatch.StartNew();
                    cacheLease = await GateSourceCacheRetention.LockAsync(cache + ".lock", lifetime.Token);
                    sourceLockWaitMs += wait.ElapsedMilliseconds;
                }
                if (!Directory.Exists(cache))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
                    await RemoteGateProcess.RunAsync("git", ["init", "--bare", "--quiet", cache],
                        directory, request.InfrastructureTimeout, lifetime.Token);
                }
                if (!Directory.Exists(repository))
                    await RemoteGateProcess.RunAsync("git", ["clone", "--bare", "--quiet", "--no-hardlinks", cache, repository],
                    directory, request.InfrastructureTimeout, lifetime.Token);
                if (!invocation.SourceFromCache)
                    await RemoteGateProcess.RunAsync("git", ["-C", repository, "fetch", "--no-tags", bundle,
                        "+refs/heads/gate-subject:refs/heads/gate-subject"],
                        directory, request.InfrastructureTimeout, lifetime.Token);
                else
                    await RemoteGateProcess.RunAsync("git", ["-C", repository, "fetch", "--no-tags", cache,
                        request.ExpectedSha!],
                        directory, request.InfrastructureTimeout, lifetime.Token);
                await RemoteGateProcess.RunAsync("git", ["-C", repository, "update-ref", "refs/heads/gate-subject", request.ExpectedSha!],
                    directory, request.InfrastructureTimeout, lifetime.Token);
                await RemoteGateProcess.RunAsync("git", ["-C", repository, "symbolic-ref", "HEAD", "refs/heads/gate-subject"],
                    directory, request.InfrastructureTimeout, lifetime.Token);
                try
                {
                    await RemoteGateProcess.RunAsync("git", ["-C", cache, "fetch", "--no-tags", repository,
                        "refs/heads/gate-subject:refs/heads/gate-cache/" + request.ExpectedSha],
                        directory, request.InfrastructureTimeout, lifetime.Token);
                }
                catch (Exception exception) when (!lifetime.IsCancellationRequested)
                {
                    logger.LogWarning(exception, "remote_gate_cache_update_failed run_id={RunId}", invocation.RunId);
                }
            }
            else
            {
                if (invocation.SourceFromCache)
                    throw new InvalidDataException("Verified host source cache is missing.");
                await RemoteGateProcess.RunAsync("git", ["clone", "--bare", "--quiet", bundle, repository],
                    directory, request.InfrastructureTimeout, lifetime.Token);
            }
            await RemoteGateProcess.RunAsync("git", ["-C", repository, "fsck", "--full",
                "--no-reflogs", "--no-progress"], directory, request.InfrastructureTimeout, lifetime.Token);
            await RemoteGateProcess.RunAsync("git", ["-C", repository, "rev-parse", "--verify",
                request.ExpectedSha! + "^{commit}"], directory, request.InfrastructureTimeout, lifetime.Token);
            if (warmIntegration) Directory.SetLastWriteTimeUtc(repository, DateTime.UtcNow);
            bareReady = sourceTimer.Elapsed;
            Report("REMOTE_GATE_OBJECTS_READY " + invocation.RunId);
            cacheLease?.Dispose();
            cacheLease = null;
            if (invocation.CachePath is { } sweepCache && invocation.SourceCacheKey is null)
            {
                try
                {
                    GateSourceCacheRetention.Sweep(Path.GetDirectoryName(sweepCache)!, sweepCache,
                        TimeProvider.System.GetUtcNow().UtcDateTime);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(exception, "remote_gate_source_cache_sweep_failed run_id={RunId}", invocation.RunId);
                }
            }
            // Source preparation includes cache maintenance before slot admission.
            bareReady = sourceTimer.Elapsed;
            var runnerLogger = logging.CreateLogger<BuildTestGateRunner>();
            var runner = runnerFactory?.Invoke(runnerLogger) ?? new BuildTestGateRunner(runnerLogger);
            runner.HostMemory ??= GateHostMemory.ForWorker(request.ReplayAfterOomKill);
            var previousArtifactDirectory = GateArtifactOutput.Current;
            var previousStageReporter = GateStageProgress.Current;
            GateArtifactOutput.Current = artifactDirectory;
            // AGT-4696: the dispatching backend shows which stage a long gate is in.
            GateStageProgress.Current = stage => Report($"REMOTE_GATE_STAGE {invocation.RunId} {stage}");
            try
            {
                result = await runner.RunAsync(request, invocation.ChangedFiles, invocation.Profile,
                    invocation.Mode, TimeSpan.FromSeconds(invocation.TimeoutSeconds), lifetime.Token);
            }
            finally
            {
                GateArtifactOutput.Current = previousArtifactDirectory;
                GateStageProgress.Current = previousStageReporter;
            }
        }
        catch (OperationCanceledException)
        {
            result = RemoteBuildTestGateRunner.Failure(request, BuildTestGateFailureKind.Cancellation,
                "Remote gate worker stopped after cancellation or its overall deadline.");
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "remote_gate_worker_failed run_id={RunId}", invocation.RunId);
            result = RemoteBuildTestGateRunner.Failure(request, BuildTestGateFailureKind.Environment,
                "Remote gate worker failed: " + exception.Message);
        }
        finally
        {
            cacheLease?.Dispose();
            integrationLease?.Dispose();
            if (Volatile.Read(ref slotHeld) != 0 && lifetime.IsCancellationRequested)
                Report($"REMOTE_GATE_SLOT {invocation.RunId} release");
            cancelWatcher.Cancel();
            sessionLost = await watch;
            try
            {
                if (!warmIntegration && Directory.Exists(repository)) Directory.Delete(repository, recursive: true);
                if (File.Exists(bundle)) File.Delete(bundle);
            }
            catch (Exception exception)
            {
                cleanupFailed = true;
                logger.LogWarning(exception, "remote_gate_worker_cleanup_failed run_id={RunId}", invocation.RunId);
            }
        }
        var sourceStages = new Dictionary<string, long>(result.StageDurationsMs)
        { ["sourceLockWait"] = sourceLockWaitMs };
        if (bareReady > TimeSpan.Zero)
            sourceStages["sourceObjects"] = Math.Max(0, (long)bareReady.TotalMilliseconds - sourceLockWaitMs);
        result = result with { StageDurationsMs = sourceStages };
        if (cleanupFailed)
            result = result with
            {
                Verdict = BuildTestGateVerdict.Fail,
                FailureKind = BuildTestGateFailureKind.Environment,
                Reason = "Remote gate source cleanup failed; gate remains blocked. " + result.Reason,
            };
        if (result.Verdict == BuildTestGateVerdict.Fail)
        {
            // The suite's own temp data can push the disk over the edge and be
            // gone by the end, so the start measurement counts as well.
            var diskAtEnd = HostDiskPressurePolicy.Decide(probe.Measure(diskPaths), new HostDiskPressureThresholds());
            result = GateDiskPressure.Attach(result,
                diskAtEnd.Level == HostDiskPressureLevel.Critical ? diskAtEnd : diskAtStart,
                Environment.MachineName);
            if (result.DiskPressure is not null)
                logger.LogWarning("remote_gate_disk_pressure run_id={RunId} reason={Reason}",
                    invocation.RunId, GateDiskPressure.Describe(result.DiskPressure));
        }
        result = AttachCancellationSource(result, Volatile.Read(ref shutdownRequested) != 0);
        result = result with { Executor = "remote-worker:" + Environment.MachineName };
        var response = new RemoteGateResponse(1, invocation.RunId, invocation.BundleSha256, result)
        { WorkerCompletedAtUtc = DateTimeOffset.UtcNow };
        var responsePath = Path.Combine(directory, "response.json");
        await File.WriteAllTextAsync(responsePath + ".tmp", JsonSerializer.Serialize(response, RemoteBuildTestGateRunner.Json));
        File.Move(responsePath + ".tmp", responsePath, overwrite: true);
        if (sessionLost)
        {
            try { Directory.Delete(directory, recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine("Remote gate session-loss cleanup failed: " + exception.Message);
            }
        }
        return 0;
    }

    private static void PruneHostCaches(GateHostCacheRoots roots, RemoteGateInvocation invocation,
        ILogger logger)
    {
        try
        {
            GateHostCachePruner.PruneIfDue(roots.NodeCompileCache, roots.GateWorkspaces, roots.StampPath,
                GateHostCachePruner.MaxAge(invocation.CachePruneAgeHours), DateTime.UtcNow,
                line => logger.LogInformation("{CachePrune}", line));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "remote_gate_cache_prune_failed run_id={RunId}", invocation.RunId);
        }
    }

    internal static BuildTestGateResult AttachCancellationSource(
        BuildTestGateResult result, bool shutdownRequested)
        => result.FailureKind == BuildTestGateFailureKind.Cancellation && shutdownRequested
            && result.CancellationReason is null
            ? result with { CancellationReason = GateCancellationReasons.Shutdown }
            : result;

    internal static void Validate(RemoteGateInvocation invocation, string directoryName)
    {
        if (invocation.Version != 1 || invocation.RunId != directoryName
            || !Regex.IsMatch(invocation.RunId, "^[0-9a-f]{32}$")
            || (invocation.InstallationId.Length > 0
                && !Regex.IsMatch(invocation.InstallationId, "^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$"))
            || !Regex.IsMatch(invocation.BundleSha256, "^[0-9a-f]{64}$")
            || (invocation.TransferBundleSha256 is { } transferDigest
                && !Regex.IsMatch(transferDigest, "^[0-9a-f]{64}$"))
            || invocation.Request is null || !invocation.Request.RequireExactSubject
            || !RemoteBuildTestGateRunner.ValidSha(invocation.Request.ExpectedSha)
            || invocation.TimeoutSeconds is < 1 or > 43200
            || invocation.OverallTimeoutSeconds < invocation.TimeoutSeconds
            || invocation.OverallTimeoutSeconds > 86400
            || invocation.Request.InfrastructureTimeout <= TimeSpan.Zero
            || invocation.GateSlots is < 1 or > 64
            || invocation.ProcessorCount is < 1 or > 64
            || (invocation.SourceFromCache && invocation.CachePath is null)
            || (invocation.SourceCacheKey is { } key && !Regex.IsMatch(key, "^[0-9a-f]{64}$"))
            || (invocation.CachePath is { } cachePath
                && (!Regex.IsMatch(cachePath, "^/[a-zA-Z0-9_./-]+/cache/[0-9a-f]{64}$")
                    || cachePath.Split('/').Any(part => part is "." or "..")))
            || invocation.Mode == PostStepMode.Off
            || invocation.Request.Sharding is { } sharding
                && (sharding.Part is { IsValid: false } || sharding.Timings is { IsWithinBounds: false }))
            throw new InvalidDataException("Remote gate invocation identity, subject, or budget is invalid.");
    }

    private static void WarnIfOversubscribed(int slots, int processors)
    {
        var hostCores = GateHostCapacity.OnlineCores(exception =>
            Console.Error.WriteLine("Could not read online host cores: " + exception.Message));
        if (IsOversubscribed(slots, processors, hostCores))
            Console.WriteLine($"REMOTE_GATE_CAPACITY_WARNING slots={slots} processors={processors} host_cores={hostCores}");
    }

    internal static bool IsOversubscribed(int slots, int processors, int hostCores)
        => (long)slots * processors > hostCores;

    internal static bool IsHeartbeatStale(DateTimeOffset now, DateTimeOffset lastWriteUtc)
        => now - lastWriteUtc > HeartbeatTimeout;

    internal static async Task<bool> WatchCancellationAsync(string directory, string installationId,
        CancellationTokenSource execution, CancellationToken ct, TimeProvider time)
    {
        using var timer = new PeriodicTimer(HeartbeatPollInterval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (installationId.Length > 0)
                {
                    var heartbeat = Path.Combine(directory, "heartbeat");
                    if (!File.Exists(heartbeat))
                    {
                        execution.Cancel();
                        return true;
                    }
                    DateTimeOffset lastWrite;
                    try { lastWrite = new DateTimeOffset(File.GetLastWriteTimeUtc(heartbeat), TimeSpan.Zero); }
                    catch (IOException) { execution.Cancel(); return true; }
                    if (IsHeartbeatStale(time.GetUtcNow(), lastWrite))
                    {
                        execution.Cancel();
                        return true;
                    }
                }
                if (File.Exists(Path.Combine(directory, "cancel")))
                {
                    execution.Cancel();
                    return false;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The owner stops this watcher after gate cleanup.
            return false;
        }
        return false;
    }

    private sealed class RemoteGateWorkerLog { }
}

/// <summary>The gate host directories the worker prunes (AGT-3866).</summary>
public sealed record GateHostCacheRoots(string NodeCompileCache, string GateWorkspaces, string StampPath)
{
    public static GateHostCacheRoots ForThisHost() => new(
        GateHostCachePruner.NodeCompileCacheRoot(
            Environment.GetEnvironmentVariable("NODE_COMPILE_CACHE"), Path.GetTempPath()),
        BuildTestGateRunner.ReviewWorkspaceRoot,
        Path.Combine(Path.GetTempPath(), "agentstudio-gate-host-prune", "last-prune"));
}

internal static class GateArtifactOutput
{
    private static readonly AsyncLocal<string?> Directory = new();
    internal static string? Current
    {
        get => Directory.Value;
        set => Directory.Value = value;
    }
}
