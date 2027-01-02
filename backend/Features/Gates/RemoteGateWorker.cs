using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Gates;

/// <summary>
/// Explicit Linux-only gate CLI. It exits before the API host and its background
/// services are created. No listener or task-workspace authority is started.
/// </summary>
public static class RemoteGateWorker
{
    internal const string SourceProbePrefix = "@source-cache-probe:";
    internal static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan HeartbeatPollInterval = TimeSpan.FromSeconds(2);

    public static async Task<int> RunAsync(string requestPath,
        Action<string>? progress = null, CancellationToken shutdown = default,
        Func<ILogger<BuildTestGateRunner>, BuildTestGateRunner>? runnerFactory = null,
        IHostFilesystemProbe? diskProbe = null, GateHostCacheRoots? cacheRoots = null,
        FileStream? sourceCacheLease = null, QuickWarmCopy? quickWarm = null)
    {
        if (!OperatingSystem.IsLinux())
        {
            Console.Error.WriteLine("The remote gate worker requires Linux; local backend execution is disabled.");
            return 2;
        }
        if (requestPath.StartsWith(SourceProbePrefix, StringComparison.Ordinal))
            return await RunSourceProbeAsync(requestPath[SourceProbePrefix.Length..], progress ?? Console.WriteLine, shutdown);
        if (requestPath == QuickCheckRuns.KindsProbe)
        {
            (progress ?? Console.WriteLine)(QuickCheckRuns.KindLine + QuickCheckRuns.Kind);
            return 0;
        }
        requestPath = Path.GetFullPath(requestPath);
        var directory = Path.GetDirectoryName(requestPath)!;
        if (Path.GetFileName(requestPath) != "request.json"
            || !Regex.IsMatch(Path.GetFileName(directory), "^[0-9a-f]{32}$")
            || new FileInfo(requestPath).Length > 2 * 1024 * 1024)
            throw new InvalidDataException("Remote gate request path or size is invalid.");
        var invocationBytes = await File.ReadAllBytesAsync(requestPath);
        var invocation = JsonSerializer.Deserialize<RemoteGateInvocation>(
            invocationBytes, RemoteBuildTestGateRunner.Json)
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
        var validation = new Stopwatch();
        var copy = new Stopwatch();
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
        // AGT-5317: every phase change of the worker reaches the server log with
        // the worker's elapsed time, so the time of a run can be read there.
        void Phase(string phase) => Report(PhaseLine(invocation.RunId, phase, sourceTimer.ElapsedMilliseconds));
        Phase("source");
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
        var watch = WatchCancellationAsync(directory, invocation.DetachedIntegration ? "" : invocation.InstallationId, lifetime, cancelWatcher.Token,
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
                validation.Start();
                await using var source = File.OpenRead(bundle);
                var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(source, lifetime.Token));
                if (!string.Equals(actual, invocation.TransferBundleSha256 ?? invocation.BundleSha256,
                    StringComparison.Ordinal))
                    throw new InvalidDataException("Remote gate source bundle digest mismatch.");
                validation.Stop();
            }
            var sha = request.ExpectedSha!;
            var budget = request.InfrastructureTimeout;
            var ct = lifetime.Token;
            var existingMirror = warmIntegration && Directory.Exists(repository);
            if (invocation.CachePath is { } cache)
            {
                if (sourceCacheLease is null)
                {
                    var wait = Stopwatch.StartNew();
                    cacheLease = await GateSourceCacheRetention.LockAsync(cache + ".lock", lifetime.Token);
                    sourceLockWaitMs += wait.ElapsedMilliseconds;
                }
                if (!Directory.Exists(cache) && invocation.SourceFromCache)
                    throw new InvalidDataException("Verified host source cache is missing.");

                copy.Start();
                try
                {
                    if (!Directory.Exists(cache))
                        await InitSourceAsync(cache, sha, directory, budget, ct);
                    if (!invocation.SourceFromCache)
                        await ImportSourceAsync(cache, bundle, directory, budget, ct);
                }
                finally { copy.Stop(); }

                validation.Start();
                string generation;
                bool needsProof;
                try
                {
                    generation = SourceGeneration(cache);
                    await RequireCommitAsync(cache, sha, directory, budget, ct);
                    needsProof = !HasSourceProof(cache, sha, generation);
                }
                finally { validation.Stop(); }
                copy.Start();
                try
                {
                    if (!existingMirror)
                        await InitSourceAsync(repository, sha, directory, budget, ct);
                    // An empty receiver gets only this commit's closure over upload-pack.
                    // A warm integration mirror can negotiate with its own existing objects.
                    await FetchSourceAsync(repository, cache, sha, directory, budget, ct, verifyObjects: needsProof);
                }
                finally { copy.Stop(); }
                validation.Start();
                try
                {
                    if (existingMirror)
                        await VerifySourceAsync(repository, sha, directory, budget, ct);
                    else
                        await RequireCommitAsync(repository, sha, directory, budget, ct);

                    if (warmIntegration && !existingMirror)
                        RecordSourceProof(repository, sha, SourceGeneration(repository));
                    if (!existingMirror && needsProof)
                        RecordSourceProof(cache, sha, generation);
                }
                finally { validation.Stop(); }
                if (!invocation.SourceFromCache)
                {
                    try
                    {
                        await SourceGitAsync(cache, ["update-ref", "refs/heads/gate-cache/" + sha, sha],
                            directory, budget, ct);
                    }
                    catch (IOException exception) when (!ct.IsCancellationRequested)
                    {
                        logger.LogWarning(exception, "remote_gate_cache_update_failed run_id={RunId}", invocation.RunId);
                    }
                }
            }
            else
            {
                if (invocation.SourceFromCache)
                    throw new InvalidDataException("Verified host source cache is missing.");
                copy.Start();
                try
                {
                    await InitSourceAsync(repository, sha, directory, budget, ct);
                    await ImportSourceAsync(repository, bundle, directory, budget, ct);
                }
                finally { copy.Stop(); }
                validation.Start();
                try { await RequireCommitAsync(repository, sha, directory, budget, ct); }
                finally { validation.Stop(); }
            }
            await SourceGitAsync(repository, ["update-ref", "refs/heads/gate-subject", sha], directory, budget, ct);
            await SourceGitAsync(repository, ["symbolic-ref", "HEAD", "refs/heads/gate-subject"], directory, budget, ct);
            if (warmIntegration) Directory.SetLastWriteTimeUtc(repository, DateTime.UtcNow);
            bareReady = sourceTimer.Elapsed;
            Report("REMOTE_GATE_OBJECTS_READY " + invocation.RunId);
            cacheLease?.Dispose();
            cacheLease = null;
            if (invocation.CachePath is { } sweepCache && sourceCacheLease is null)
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
            var previousPhaseReporter = GateRunPhaseProgress.Current;
            GateRunPhaseProgress.Current = (phase, _) => Phase(phase);
            Phase(GateRunPhases.Queue);
            quickWarm ??= QuickWarmCopy.ForThisHost();
            if (!quickWarm.Enabled) quickWarm.RequestStop();
            try
            {
                var limit = TimeSpan.FromSeconds(invocation.TimeoutSeconds);
                result = request.IsQuickCheck
                    ? await runner.RunQuickCheckAsync(request, artifactDirectory, limit, lifetime.Token,
                        quickWarm.ReadyFor(request.ResourceProject))
                    : await runner.RunAsync(request, invocation.ChangedFiles, invocation.Profile,
                        invocation.Mode, limit, lifetime.Token);
            }
            finally
            {
                GateArtifactOutput.Current = previousArtifactDirectory;
                GateStageProgress.Current = previousStageReporter;
                GateRunPhaseProgress.Current = previousPhaseReporter;
            }
            if (request.IsQuickCheck && invocation.CachePath is { } warmSource)
                await quickWarm.FollowLiveAsync(request.ResourceProject, warmSource, repository, sha, logger, ct);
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
            validation.Stop();
            copy.Stop();
            cacheLease?.Dispose();
            integrationLease?.Dispose();
            if (Volatile.Read(ref slotHeld) != 0 && lifetime.IsCancellationRequested)
                Report($"REMOTE_GATE_SLOT {invocation.RunId} release");
            Phase("cleanup");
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
        {
            ["sourceLockWait"] = sourceLockWaitMs,
            ["sourceValidation"] = validation.ElapsedMilliseconds,
            ["sourceCopyImport"] = copy.ElapsedMilliseconds,
        };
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
        {
            WorkerCompletedAtUtc = DateTimeOffset.UtcNow,
            InvocationSha256 = invocation.DetachedIntegration
                ? Convert.ToHexStringLower(SHA256.HashData(invocationBytes)) : null,
        };
        var responsePath = Path.Combine(directory, "response.json");
        var serialized = JsonSerializer.SerializeToUtf8Bytes(response, RemoteBuildTestGateRunner.Json);
        if (serialized.Length > 16 * 1024 * 1024 && result.Processes.Any(process => process.CaseReport is not null))
            serialized = JsonSerializer.SerializeToUtf8Bytes(response with { Result = result.WithoutCaseReports() },
                RemoteBuildTestGateRunner.Json);
        await File.WriteAllBytesAsync(responsePath + ".tmp", serialized);
        File.Move(responsePath + ".tmp", responsePath, overwrite: true);
        Phase("result-written");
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

    /// <summary>AGT-5317: one worker phase change; the transport writes it to the server log.</summary>
    internal static string PhaseLine(string runId, string phase, long elapsedMs)
        => FormattableString.Invariant($"REMOTE_GATE_PHASE {runId} {phase} {elapsedMs}");

    private static async Task<int> RunSourceProbeAsync(string argument, Action<string> report, CancellationToken ct)
    {
        var fields = argument.Split(':', 2);
        if (fields.Length != 2 || !RemoteBuildTestGateRunner.ValidSha(fields[0]) || !ValidCachePath(fields[1]))
            throw new InvalidDataException("Invalid remote gate cache probe.");
        var (sha, cache) = (fields[0], fields[1]);
        var timer = Stopwatch.StartNew();
        await using var lease = await GateSourceCacheRetention.LockAsync(cache + ".lock", ct);
        report(FormattableString.Invariant($"CACHE_WAIT_MS {timer.ElapsedMilliseconds}"));
        timer.Restart();
        var state = await PullGateDaemon.InspectCacheAsync(cache, sha, Path.GetDirectoryName(cache)!, ct);
        if (state == PullGateDaemon.GateSourceCacheState.Corrupt)
            PullGateDaemon.DiscardCache(cache);
        else if (state == PullGateDaemon.GateSourceCacheState.Ready)
            report("CACHE_WARM");
        else if (state == PullGateDaemon.GateSourceCacheState.HealthyWithoutSubject &&
            await PullGateDaemon.CacheTipAsync(cache, Path.GetDirectoryName(cache)!, ct) is { } tip)
            report(tip);
        report(FormattableString.Invariant($"CACHE_VALIDATION_MS {timer.ElapsedMilliseconds}"));
        return 0;
    }

    internal static Task SourceGitAsync(string repository, IReadOnlyList<string> args, string cwd,
        TimeSpan budget, CancellationToken ct, Action<string>? output = null)
        => RemoteGateProcess.RunAsync("git", ["--no-replace-objects", "-C", repository, .. args],
            cwd, budget, ct, output);

    private static Task InitSourceAsync(string repository, string sha, string cwd, TimeSpan budget, CancellationToken ct)
        => RemoteGateProcess.RunAsync("git", ["init", "--bare", "--quiet",
            sha.Length == 64 ? "--object-format=sha256" : "--object-format=sha1", repository], cwd, budget, ct);

    private static Task ImportSourceAsync(string repository, string bundle, string cwd,
        TimeSpan budget, CancellationToken ct)
        => FetchSourceAsync(repository, bundle, "refs/heads/gate-subject", cwd, budget, ct, verifyObjects: true);

    private static Task FetchSourceAsync(string destination, string source, string subject, string cwd,
        TimeSpan budget, CancellationToken ct, bool verifyObjects)
        => SourceGitAsync(destination, ["-c", "fetch.unpackLimit=1", "-c",
            verifyObjects ? "fetch.fsckObjects=true" : "fetch.fsckObjects=false",
            "fetch", "--no-tags", "--no-recurse-submodules", "--no-auto-maintenance", "--no-write-fetch-head",
            source, subject], cwd, budget, ct);

    internal static async Task RequireCommitAsync(string repository, string sha, string cwd, TimeSpan budget,
        CancellationToken ct)
    {
        string? resolved = null;
        await SourceGitAsync(repository, ["rev-parse", "--verify", sha + "^{commit}"], cwd, budget, ct,
            line => resolved = line);
        if (!string.Equals(resolved, sha, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Gate source does not resolve to the requested commit.");
    }

    internal static bool HasIndependentObjectStore(string repository)
        => !File.Exists(Path.Combine(repository, "shallow"))
            && !File.Exists(Path.Combine(repository, "info", "grafts"))
            && !File.Exists(Path.Combine(repository, "objects", "info", "alternates"));

    // Metadata keys the memo across worker processes. An independent Git fetch
    // still checks object identities and connectivity at the materialization boundary.
    private static string SourceGeneration(string repository)
    {
        if (!HasIndependentObjectStore(repository))
            throw new IOException("Gate source requires a complete, independent object store.");
        var objects = new DirectoryInfo(Path.Combine(repository, "objects"));
        var inventory = new StringBuilder();
        foreach (var file in objects.EnumerateFiles("*", SearchOption.AllDirectories)
            .OrderBy(file => file.FullName, StringComparer.Ordinal))
            inventory.Append(Path.GetRelativePath(objects.FullName, file.FullName)).Append('|')
                .Append(file.Length).Append('|').Append(file.LastWriteTimeUtc.Ticks).Append('\n');
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(inventory.ToString())));
    }

    internal static string SourceProofPath(string repository, string sha)
        => Path.Combine(repository, "source-verified", sha.ToLowerInvariant());

    private static bool HasSourceProof(string repository, string sha, string generation)
    {
        try { return File.ReadAllText(SourceProofPath(repository, sha)) == generation; }
        catch (IOException exception)
        {
            AgentStudio.Shared.SilentCatch.Note(exception, "Gate source proof unavailable");
            return false;
        }
    }

    private static void RecordSourceProof(string repository, string sha, string generation)
    {
        var path = SourceProofPath(repository, sha);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // A truncated marker on interruption cannot equal the generation.
            File.WriteAllText(path, generation);
        }
        catch (IOException exception)
        {
            AgentStudio.Shared.SilentCatch.Note(exception, "Gate source proof could not be saved");
        }
    }

    internal static async Task VerifySourceAsync(string repository, string sha, string cwd, TimeSpan budget,
        CancellationToken ct, bool commitKnown = false)
    {
        var generation = SourceGeneration(repository);
        if (!commitKnown)
            await RequireCommitAsync(repository, sha, cwd, budget, ct);
        if (HasSourceProof(repository, sha, generation)) return;
        var validation = Directory.CreateTempSubdirectory("agentstudio-gate-source-proof-");
        try
        {
            await InitSourceAsync(validation.FullName, sha, cwd, budget, ct);
            await FetchSourceAsync(validation.FullName, repository, sha, cwd, budget, ct, verifyObjects: true);
            await RequireCommitAsync(validation.FullName, sha, cwd, budget, ct);
            RecordSourceProof(repository, sha, generation);
        }
        finally { validation.Delete(recursive: true); }
    }

    private static bool ValidCachePath(string cache)
        => Regex.IsMatch(cache, "^/[a-zA-Z0-9_./-]+/cache/[0-9a-f]{64}$")
            && !cache.Split('/').Any(part => part is "." or "..");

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
        if (invocation.Version != RemoteGateInvocation.VersionOf(invocation.Request)
            || invocation.Request?.RunKind is not (null or QuickCheckRuns.Kind)
            || invocation.RunId != directoryName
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
            || (invocation.CachePath is { } cachePath && !ValidCachePath(cachePath))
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
