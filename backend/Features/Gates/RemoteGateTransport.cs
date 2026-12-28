using System.Diagnostics;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Gates;

/// <summary>
/// Bounded emergency transport for exact integration/promotion candidates.
/// This does not mint Task Server run authority or publish a repository ref.
/// </summary>
public sealed class RemoteGateTransport : IRemoteGateTransport
{
    internal static readonly EventId OrphanedRunCancelledEvent =
        new(1, "remote gate run orphaned and cancelled");
    /// <summary>
    /// Age after which a GUID run folder under the local transport root is
    /// treated as abandoned. The folder is last written at request.json; before
    /// response.json can be the next write, at most 2 x InfrastructureTimeout
    /// (remote mkdir, request scp), the bundle scp (at most
    /// max(InfrastructureTimeout, 1,024 s) under the 1 GiB limit), the worker
    /// SSH wait (at most 86,400 s + 150 s) and one more InfrastructureTimeout for
    /// the response scp itself can pass. With Stable's 480 s that is about
    /// 24.7 h. 26 h stays safe while InfrastructureTimeout is at most about
    /// 29 minutes.
    /// </summary>
    internal static readonly TimeSpan StaleRunFolderAge = TimeSpan.FromHours(26);

    internal static readonly TimeSpan SweepInterval = TimeSpan.FromHours(1);

    private const long NeverSwept = long.MinValue;

    private readonly IConfiguration _configuration;
    private readonly ILogger<RemoteGateTransport> _logger;
    private readonly TimeProvider _time;
    private readonly string _localRoot;
    private readonly RemoteGateRunRegistry _runs;
    private readonly Action<string> _deleteDirectory;
    private readonly GateSlotUsageTracker _slotUsage;
    private readonly PullGateStore? _pullGates;
    private readonly GateCapacitySettings? _capacity;
    private readonly GateDurationHistory _durations;
    private static readonly ConcurrentDictionary<string, byte> LiveRuns = new(StringComparer.Ordinal);
    private readonly Func<RemoteGateRunRecord, bool> _ownerIsAlive;
    private readonly OrchestratorLog? _activity;
    private readonly AgentStudio.Tasks.TaskScannerService? _scanner;
    private readonly Func<string, IReadOnlyList<string>, string, TimeSpan, CancellationToken, Action<string>?, Task> _runProcess;
    private readonly string _section;
    // A relocation replay is bound to one host; every options read refuses another.
    private readonly string? _pinnedHost;
    private readonly GateHostOutageMonitor? _hostHealth;
    private DateTimeOffset? _orphanSweepDeferredFor;
    private long _lastSweepTicks = NeverSwept;

    public RemoteGateTransport(IConfiguration configuration, ILogger<RemoteGateTransport> logger,
        TimeProvider? timeProvider = null, GateSlotUsageTracker? slotUsage = null,
        OrchestratorLog? activity = null, AgentStudio.Tasks.TaskScannerService? scanner = null,
        PullGateStore? pullGates = null, GateDurationHistory? durations = null,
        GateCapacitySettings? capacity = null, GateHostOutageMonitor? hostHealth = null)
        : this(configuration, logger, timeProvider ?? TimeProvider.System,
            Path.Combine(Path.GetTempPath(), "agentstudio-gate-transport"),
            WorktreeDirectoryCleanup.DeleteDirectoryWithoutFollowingReparsePoints, slotUsage,
            runRegistry: CreateDefaultRegistrySafe(timeProvider ?? TimeProvider.System, configuration, logger),
            activity: activity, scanner: scanner, pullGates: pullGates, durations: durations,
            capacity: capacity, hostHealth: hostHealth)
    {
    }

    /// <summary>
    /// A transport to an additional shard host (AGT-3232): its options come
    /// from <paramref name="section"/>, with unset values taken from
    /// <c>RemoteGate</c>.
    /// </summary>
    internal RemoteGateTransport(IConfiguration configuration, ILogger<RemoteGateTransport> logger,
        string section, GateSlotUsageTracker slotUsage, TimeProvider? timeProvider = null,
        OrchestratorLog? activity = null, AgentStudio.Tasks.TaskScannerService? scanner = null,
        GateDurationHistory? durations = null, GateCapacitySettings? capacity = null, string? pinnedHost = null)
        : this(configuration, logger, timeProvider ?? TimeProvider.System,
            Path.Combine(Path.GetTempPath(), "agentstudio-gate-transport"),
            WorktreeDirectoryCleanup.DeleteDirectoryWithoutFollowingReparsePoints, slotUsage,
            runRegistry: CreateDefaultRegistrySafe(timeProvider ?? TimeProvider.System, configuration, logger),
            activity: activity, scanner: scanner, durations: durations, capacity: capacity)
    {
        _section = section;
        _pinnedHost = pinnedHost;
    }

    internal RemoteGateTransport(IConfiguration configuration, ILogger<RemoteGateTransport> logger,
        TimeProvider timeProvider, string localRoot, Action<string> deleteDirectory,
        GateSlotUsageTracker? slotUsage = null,
        Func<string, IReadOnlyList<string>, string, TimeSpan, CancellationToken, Action<string>?, Task>? runProcess = null,
        RemoteGateRunRegistry? runRegistry = null,
        Func<RemoteGateRunRecord, bool>? ownerIsAlive = null,
        OrchestratorLog? activity = null, AgentStudio.Tasks.TaskScannerService? scanner = null,
        string section = RemoteGateOptions.PrimarySection,
        PullGateStore? pullGates = null, GateDurationHistory? durations = null,
        GateCapacitySettings? capacity = null, GateHostOutageMonitor? hostHealth = null)
    {
        _section = section;
        // The one gate host health state describes the primary host only.
        _hostHealth = section == RemoteGateOptions.PrimarySection ? hostHealth : null;
        _configuration = configuration;
        _logger = logger;
        _time = timeProvider;
        _localRoot = localRoot;
        _runs = runRegistry ?? new RemoteGateRunRegistry(localRoot + ".run-records", timeProvider);
        if (!Regex.IsMatch(_runs.InstallationId, "^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$"))
            throw new InvalidDataException("Remote gate installation id is invalid.");
        _deleteDirectory = deleteDirectory;
        _slotUsage = slotUsage ?? new GateSlotUsageTracker(clock: timeProvider);
        _pullGates = pullGates;
        _capacity = capacity;
        _durations = durations ?? GateDurationHistory.InMemory();
        _runProcess = runProcess ?? RemoteGateProcess.RunAsync;
        _ownerIsAlive = ownerIsAlive ?? IsOwnerProcessAlive;
        _activity = activity;
        _scanner = scanner;
    }

    public async Task<BuildTestGateResult> RunAsync(BuildTestGateRequest request,
        IReadOnlyList<string>? changedFiles, BuildProfile? profile,
        PostStepMode mode, TimeSpan timeout, CancellationToken ct)
    {
        var options = CurrentOptions();
        var binding = _section == RemoteGateOptions.PrimarySection && request.Sharding?.Part is null
            ? request.DetachedRun : null;
        if (binding?.Flight is { } existing)
            return await WaitForDetachedAsync(existing, request, ct).ConfigureAwait(false);
        _slotUsage.Configure(options.GateSlots);
        var runId = Guid.NewGuid().ToString("N");
        using var dispatch = _slotUsage.TryBeginDispatch(runId)
            ?? throw new IOException("The gate host is drained for a service restart.");
        if (_pullGates?.HasRestartFence(options.Host) == true)
            throw new IOException("The gate host is drained for a service restart.");
        var local = Path.Combine(_localRoot, runId);
        var remote = options.Root + "/" + runId;
        var infra = request.InfrastructureTimeout > TimeSpan.Zero
            ? request.InfrastructureTimeout : TimeSpan.FromMinutes(2);
        var cacheKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            (request.Project ?? Path.GetFullPath(request.RepositoryPath))
                + (request.IntegrationPriority ? "\0integration" : "")))).ToLowerInvariant();
        var cache = options.Root + "/cache/" + cacheKey;
        var historyKey = request.Project ?? Path.GetFullPath(request.RepositoryPath);
        var estimate = _durations.Estimate(historyKey);
        _logger.LogInformation("remote_gate_duration_class run_id={RunId} project={Project} class={Class} median_seconds={MedianSeconds} samples={Samples}",
            runId, historyKey, estimate.Class, estimate.Median?.TotalSeconds, estimate.Samples);
        // AGT-4696: the run budget, and with it the worker deadline, follows the gate's duration class.
        var budgetKey = GateClassBudgetPolicy.ClassKey(historyKey, request);
        var budgetEstimate = _durations.Estimate(budgetKey);
        var classBudget = GateClassBudgetPolicy.Budget(budgetEstimate);
        var configuredTimeout = timeout;
        // The limit of a short check is part of its contract and never follows the history of other gates.
        if (!request.IsQuickCheck) timeout = GateClassBudgetPolicy.RunTimeout(configuredTimeout, budgetEstimate);
        _logger.LogInformation("remote_gate_class_budget run_id={RunId} project={Project} executor={Executor} level={Level} median_seconds={MedianSeconds} samples={Samples} class_budget_seconds={ClassBudgetSeconds} configured_seconds={ConfiguredSeconds} run_seconds={RunSeconds}",
            runId, historyKey, request.Executor, request.RequiredTestLevel, budgetEstimate.Median?.TotalSeconds,
            budgetEstimate.Samples, classBudget?.TotalSeconds, configuredTimeout.TotalSeconds, timeout.TotalSeconds);
        var queue = request.QueueWaitTimeout ?? timeout + infra;
        var overallSeconds = checked((int)Math.Ceiling((queue + timeout + infra * 3 + TimeSpan.FromMinutes(2)).TotalSeconds));
        if (overallSeconds is < 1 or > 86400)
            throw new InvalidOperationException("Remote gate total budget must be at most 24 hours.");
        TrySweepStaleRunFolders();
        Directory.CreateDirectory(local);
        var sourceTimer = Stopwatch.StartNew();
        var remoteCreationAttempted = false;
        try
        {
            if (request.IsQuickCheck) await RequireQuickCheckWorkerAsync(options, local, infra, ct).ConfigureAwait(false);
            _slotUsage.Queued(runId, historyKey, request.GateId, estimate.Class, classBudget);
            long sourcePackKiB = 0;
            var preparationBudget = infra;
            var repository = Path.Combine(local, "source.git");
            var knownTips = new List<string>();
            var warm = false;
            long? cacheWaitMs = null;
            long? cacheValidationMs = null;
            var probe = Quote(RemoteGateWorker.SourceProbePrefix + request.ExpectedSha + ":" + cache);
            // Older workers reject the probe argument. They can still receive a full bundle.
            await Ssh(options, local, "umask 077; dotnet " + Quote(options.WorkerPath)
                + " --remote-build-test-gate-worker " + probe + " || printf 'CACHE_PROBE_UNAVAILABLE\\n'",
                infra, ct, line =>
                {
                    if (line == "CACHE_WARM") warm = true;
                    else if (line == "CACHE_PROBE_UNAVAILABLE")
                    {
                        warm = false;
                        knownTips.Clear();
                        _logger.LogInformation("remote_gate_source_probe_unavailable run_id={RunId}", runId);
                    }
                    else if (line.StartsWith("CACHE_WAIT_MS ", StringComparison.Ordinal)
                        && long.TryParse(line["CACHE_WAIT_MS ".Length..], out var wait))
                        cacheWaitMs = wait;
                    else if (line.StartsWith("CACHE_VALIDATION_MS ", StringComparison.Ordinal)
                        && long.TryParse(line["CACHE_VALIDATION_MS ".Length..], out var validation))
                        cacheValidationMs = validation;
                    else if (RemoteBuildTestGateRunner.ValidSha(line)) knownTips.Add(line);
                });
            var bundle = Path.Combine(local, "source.bundle");
            if (!warm)
            {
                await Git(local, ["-C", Path.GetFullPath(request.RepositoryPath), "count-objects", "-v"], infra, ct,
                    line =>
                    {
                        if (line.StartsWith("size-pack: ", StringComparison.Ordinal)
                            && long.TryParse(line[11..], out var value)) sourcePackKiB = value;
                    });
                preparationBudget = TransferBudget(infra, checked(sourcePackKiB * 1024));
                // Integration already holds the source candidate under its lane journal.
                // Share its local object store while freezing the bundle instead of
                // copying the complete history before producing a thin transfer.
                if (request.IntegrationPriority)
                    await Git(local, ["clone", "--bare", "--shared", "--no-tags", "--quiet",
                        Path.GetFullPath(request.RepositoryPath), repository], preparationBudget, ct);
                else
                {
                    await Git(local, ["init", "--bare", "--quiet", repository], infra, ct);
                    await GitPrepared(local, ["-C", repository, "fetch", "--no-tags", "--no-recurse-submodules",
                        Path.GetFullPath(request.RepositoryPath), request.ExpectedSha!], preparationBudget,
                        sourcePackKiB * 1024, "fetch", ct);
                }
                // Only this private repository receives the gate ref.

                await Git(local, ["-C", repository, "update-ref", "refs/heads/gate-subject",
                    request.ExpectedSha!], infra, ct);
                var includedTips = new List<string>();
                // Only exclude cache tips that are ancestors of this exact subject.
                foreach (var tip in knownTips)
                {
                    if (!string.Equals(tip, request.ExpectedSha, StringComparison.OrdinalIgnoreCase)
                        && await GitIsAncestor(local, repository, tip, request.ExpectedSha!, preparationBudget, ct))
                    {
                        includedTips.Add(tip);
                        break;
                    }
                }
                await GitPrepared(local, BundleArguments(repository, bundle, includedTips),
                    preparationBudget, sourcePackKiB * 1024, "bundle", ct);
            }
            var bundleBytes = warm ? 0 : new FileInfo(bundle).Length;
            if (bundleBytes > 1024L * 1024 * 1024)
                throw new InvalidOperationException("Remote gate source bundle exceeds the 1 GiB transport limit.");
            var transferBudget = TransferBudget(infra, bundleBytes);
            var workerInfrastructureBudget = preparationBudget > transferBudget ? preparationBudget : transferBudget;
            overallSeconds = checked((int)Math.Ceiling((queue + timeout + workerInfrastructureBudget * 3
                + transferBudget + TimeSpan.FromMinutes(2)).TotalSeconds));
            if (overallSeconds > 86400)
                throw new InvalidOperationException("Remote gate total budget must be at most 24 hours.");
            string digest;
            if (warm) digest = new string('0', 64);
            else
            {
                await using var input = File.OpenRead(bundle);
                digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(input, ct));
            }
            var invocation = new RemoteGateInvocation(RemoteGateInvocation.VersionOf(request), runId, digest,
                request with
                {
                    RepositoryPath = "source.git",
                    ResourceProject = GateStageContext.ProjectKey(request),
                    WatchPath = null,
                    JobFolderPath = null,
                    SubjectRef = "refs/heads/gate-subject",
                    ToolchainIdentity = null,
                    InfrastructureTimeout = workerInfrastructureBudget,
                    OnMachineGateAcquired = null,
                    OnMachineGateWaiting = null,
                    OnMachineGateSlotAcquired = null,
                    OnMachineGateSlotWaiting = null,
                    OnBatchLaneWaiting = null,
                    DurationClass = estimate.Class,
                    EstimatedDurationSeconds = budgetEstimate.Median?.TotalSeconds,
                }, changedFiles, profile, mode, checked((int)Math.Ceiling(timeout.TotalSeconds)), overallSeconds)
            { CachePath = cache, SourceFromCache = warm,
                GateSlots = options.GateSlots, ProcessorCount = options.ProcessorCount,
                CachePruneAgeHours = options.CachePruneAgeHours };
            invocation = invocation with
            {
                InstallationId = _runs.InstallationId,
                DetachedIntegration = binding is not null,
            };
            var invocationBytes = JsonSerializer.SerializeToUtf8Bytes(invocation, RemoteBuildTestGateRunner.Json);
            await File.WriteAllBytesAsync(Path.Combine(local, "request.json"), invocationBytes, ct);
            var deadline = _time.GetUtcNow() + TimeSpan.FromSeconds(overallSeconds + 150) + infra + transferBudget;
            TrackLiveRun(runId);
            _runs.Record(runId, options.Host, options.Root, request.Project, request.WatchPath,
                binding is null ? null : deadline + StaleRunFolderAge);
            // SSH can fail after mkdir succeeds on the host. From this point,
            // cleanup must prove the directory is gone before dropping its record.
            remoteCreationAttempted = true;
            await Ssh(options, local,
                "umask 077; mkdir -p -- " + Quote(options.Root) + "; mkdir -- " + Quote(remote), infra, ct);
            var transfer = Stopwatch.StartNew();
            try
            {
                if (!warm)
                    await Scp(options, local, "source.bundle", options.Host + ":" + remote + "/source.bundle", transferBudget, ct);
            }
            catch (Exception exception) when (exception is IOException or TimeoutException)
            {
                throw new IOException(TransferFailure(bundleBytes, transfer.Elapsed, transferBudget, exception.Message), exception);
            }
            transfer.Stop();
            _logger.LogInformation("remote_gate_bundle_transferred run_id={RunId} bundle_bytes={BundleBytes} transfer_ms={TransferMs} budget_seconds={BudgetSeconds}",
                runId, bundleBytes, transfer.ElapsedMilliseconds, transferBudget.TotalSeconds);
            _logger.LogInformation("remote_gate_source_ready run_id={RunId} bytes={Bytes} ready_ms={ReadyMs} cache_hit={CacheHit}",
                runId, bundleBytes, transfer.ElapsedMilliseconds, warm);
            await Scp(options, local, "request.json", options.Host + ":" + remote + "/request.json", infra, ct);
            await Ssh(options, local, "touch -- " + Quote(remote + "/heartbeat"), infra, ct);
            var dispatchReady = sourceTimer.Elapsed;
            long workerSourceReadyMs = -1;
            _logger.LogInformation("remote_gate_dispatched run_id={RunId} host={Host} expected_sha={ExpectedSha} bundle_sha256={Digest} bundle_bytes={BundleBytes} transfer_ms={TransferMs}",
                runId, options.Host, request.ExpectedSha, digest, bundleBytes, transfer.ElapsedMilliseconds);
            var command = WorkerCommand(remote, overallSeconds, options);
            if (binding is not null)
            {
                binding.Bind(invocation, Convert.ToHexStringLower(SHA256.HashData(invocationBytes)),
                    options, deadline, bundleBytes, transfer.ElapsedMilliseconds);
                var worker = "test ! -e cancel && test ! -e started && touch started || exit 0; "
                    + "test \"$(sha256sum request.json | cut -d ' ' -f 1)\" = "
                    + Quote(binding.Flight!.InvocationDigest) + " && ( " + command + " ); touch exited";
                // The wrapper releases the SSH session immediately. The marker
                // and lock prevent a second launch even if that reply is lost.
                var detached = "cd " + Quote(remote) + " && { nohup flock worker-start.lock sh -c "
                    + Quote(worker) + " </dev/null >worker.log 2>&1 & }";
                try
                {
                    // The run is recorded. A stopping Studio must not cut the launch it cannot repeat.
                    await Ssh(options, local, detached, infra, request.IsQuickCheck ? CancellationToken.None : ct)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (request.IsQuickCheck && exception is IOException or TimeoutException)
                {
                    _logger.LogWarning(exception, "remote_gate_quick_check_launch_unconfirmed run_id={RunId}", runId);
                }
                return await WaitForDetachedAsync(binding.Flight!, request, ct).ConfigureAwait(false);
            }
            Exception? workerExit = null;
            using (var heartbeatStop = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                var heartbeat = RefreshHeartbeatAsync(options, local, remote, infra, heartbeatStop.Token);
                try
                {
                    await Ssh(options, local, command, TimeSpan.FromSeconds(overallSeconds + 150), ct,
                        line =>
                        {
                            if (line.StartsWith("REMOTE_GATE_SOURCE_READY " + runId + " ", StringComparison.Ordinal)
                                && long.TryParse(line[("REMOTE_GATE_SOURCE_READY " + runId + " ").Length..],
                                    out var readyMs))
                            {
                                workerSourceReadyMs = readyMs;
                                _logger.LogInformation("remote_gate_source_checkout_ready run_id={RunId} bytes={Bytes} ready_seconds={ReadySeconds}",
                                    runId, bundleBytes, (dispatchReady + TimeSpan.FromMilliseconds(readyMs)).TotalSeconds);
                            }
                            ReportWorkerLine(line, runId, options.Host, request);
                        });
                }
                catch (Exception exception) when (exception is IOException or TimeoutException
                    && !ct.IsCancellationRequested)
                {
                    // AGT-5317: a worker that wrote its result and was then ended
                    // by the outer limit still judged the run; the result decides.
                    workerExit = exception;
                }
                finally
                {
                    heartbeatStop.Cancel();
                    try { await heartbeat; }
                    catch (OperationCanceledException exception) when (heartbeatStop.IsCancellationRequested)
                    {
                        _logger.LogDebug(exception, "remote_gate_heartbeat_stopped run_id={RunId}", runId);
                    }
                }
            }
            var handBack = Stopwatch.StartNew();
            try
            {
                await Scp(options, local, options.Host + ":" + remote + "/response.json", "response.json", infra, ct);
            }
            catch (Exception exception) when (workerExit is not null
                && exception is IOException or TimeoutException && !ct.IsCancellationRequested)
            {
                _logger.LogDebug(exception, "remote_gate_response_missing run_id={RunId}", runId);
            }
            var responsePath = Path.Combine(local, "response.json");
            if (workerExit is not null)
            {
                // No result file: the worker's own exit is the failure to report.
                if (!File.Exists(responsePath))
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(workerExit).Throw();
                _logger.LogWarning("remote_gate_worker_exit_after_result run_id={RunId} host={Host} exit={Exit}",
                    runId, options.Host, workerExit.Message);
            }
            if (new FileInfo(responsePath).Length > 16 * 1024 * 1024)
                throw new InvalidDataException("Remote gate response exceeds the evidence limit.");
            var response = JsonSerializer.Deserialize<RemoteGateResponse>(
                await File.ReadAllTextAsync(responsePath, ct), RemoteBuildTestGateRunner.Json)
                ?? throw new InvalidDataException("Remote gate response is empty.");
            if (_slotUsage.HeldFor(runId) is { } held)
            {
                _durations.Record(historyKey, held);
                _durations.Record(budgetKey, held);
            }
            var readySeconds = workerSourceReadyMs < 0 ? (double?)null
                : (dispatchReady + TimeSpan.FromMilliseconds(workerSourceReadyMs)).TotalSeconds;
            _logger.LogInformation("remote_gate_source_checkout_summary run_id={RunId} bytes={Bytes} ready_seconds={ReadySeconds}",
                runId, bundleBytes, readySeconds);
            var stages = new Dictionary<string, long>(response.Result.StageDurationsMs)
            {
                ["bundleTransfer"] = transfer.ElapsedMilliseconds,
                ["bundlePreparation"] = Math.Max(0, (long)dispatchReady.TotalMilliseconds - transfer.ElapsedMilliseconds
                    - cacheWaitMs.GetValueOrDefault() - cacheValidationMs.GetValueOrDefault()),
                ["verdictHandBack"] = handBack.ElapsedMilliseconds,
            };
            if (cacheWaitMs is { } waitMs)
                stages["sourceLockWait"] = stages.GetValueOrDefault("sourceLockWait") + waitMs;
            if (cacheValidationMs is { } validationMs)
                stages["sourceValidation"] = stages.GetValueOrDefault("sourceValidation") + validationMs;
            return AcceptResponse(response, runId, digest, options.Host, request.Executor,
                bundleBytes, transfer.Elapsed, readySeconds, includeReady: true)
                with { GrantedCores = response.Result.GrantedCores ?? options.ProcessorCount, StageDurationsMs = stages };
        }
        finally
        {
            _slotUsage.Released(runId);
            try
            {
                if (remoteCreationAttempted && binding?.Flight is null)
                {
                    // Cancellation is a worker-owned marker, not an arbitrary PID
                    // kill. The worker observes it while queued or executing. An
                    // independent host timeout still bounds a broken SSH link.
                    var cleanup = CleanupCommand(remote);
                    try
                    {
                        await Ssh(options, local, cleanup, TimeSpan.FromSeconds(50), CancellationToken.None);
                        await Ssh(options, local, "test ! -e " + Quote(remote), TimeSpan.FromSeconds(10), CancellationToken.None);
                        _runs.Remove(runId);
                    }
                    catch (Exception exception)
                    {
                        _logger.LogWarning(exception, "remote_gate_cleanup_pending host={Host} run_id={RunId}", options.Host, runId);
                    }
                }
                else if (binding?.Flight is not null && ct.IsCancellationRequested && !request.IsQuickCheck)
                {
                    try
                    {
                        await Ssh(options, local, "touch -- " + Quote(remote + "/cancel"),
                            TimeSpan.FromSeconds(10), CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or TimeoutException)
                    {
                        _logger.LogWarning(ex, "remote_gate_cancel_pending run_id={RunId}", runId);
                    }
                }
                else if (!remoteCreationAttempted && _runs.ReadAll().Any(record => record.RunId == runId))
                    _runs.Remove(runId);
            }
            finally
            {
                LiveRuns.TryRemove(_runs.ProcessInstance + ":" + runId, out _);
                DeleteLocalRunFolder(local, runId);
            }
        }
    }

    private async Task<BuildTestGateResult> WaitForDetachedAsync(DetachedGateRun flight,
        BuildTestGateRequest request, CancellationToken ct)
    {
        var progress = new HashSet<string>(StringComparer.Ordinal);
        DateTimeOffset? silentSince = null;
        while (true)
        {
            BuildTestGateResult? result = null;
            try
            {
                result = await ReadDetachedAsync(flight, request.ExpectedSha!, ct, line =>
                {
                    if (progress.Add(line)) ReportWorkerLine(line, flight.RunId, flight.Host, request);
                }, request.OnArtifacts).ConfigureAwait(false);
                silentSince = null;
            }
            catch (Exception exception) when (request.IsQuickCheck && exception is IOException or TimeoutException)
            {
                silentSince ??= _time.GetUtcNow();
                if (_time.GetUtcNow() - silentSince >= QuickCheckRuns.Silence)
                    throw new GateHostSilentException("The gate host stopped answering.", exception);
            }
            if (result is not null)
            {
                if (!request.IsQuickCheck && _slotUsage.HeldFor(flight.RunId) is { } held)
                    _durations.Record(request.Project ?? Path.GetFullPath(request.RepositoryPath), held);
                return result;
            }
            await Task.Delay(TimeSpan.FromSeconds(5), _time, ct).ConfigureAwait(false);
        }
    }

    internal void ReleaseHandoffEvidence(DetachedGateRun flight)
    {
        if (!IsRunFolderName(flight.RunId) || flight.InstallationId != _runs.InstallationId) return;
        try { _runs.ReleaseHandoff(flight.RunId); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "remote_gate_cleanup_pending run_id={RunId}", flight.RunId);
        }
    }

    internal async Task<BuildTestGateResult?> ReadDetachedAsync(DetachedGateRun flight,
        string expectedSha, CancellationToken ct, Action<string>? progress = null,
        Action<string>? artifacts = null)
    {
        var options = CurrentOptions();
        if (!IsRunFolderName(flight.RunId) || flight.InstallationId != _runs.InstallationId
            || flight.Host != options.Host || flight.Root != options.Root)
            // AGT-4749: this installation can never read that run, so it settles
            // like a lost worker instead of holding the ref until a person acts.
            throw new InvalidDataException("The integration handoff's worker host or installation is unavailable.");

        var remote = options.Root + "/" + flight.RunId;
        var cwd = Path.GetTempPath();
        var state = "";
        var progressCommand = progress is null ? "" : """
            if [ -f worker.log ]; then grep -E '^REMOTE_GATE_(WAITING|SLOT|ACQUIRED) ' worker.log | tail -n 20; fi;
            """;
        try
        {
            await Ssh(options, cwd, DetachedProbeCommand(remote, progressCommand, options.DetachedWorkerStartGrace),
                TimeSpan.FromSeconds(15), ct, line =>
                {
                    if (line is "READY" or "LOST" or WorkerGoneMarker) state = line;
                    else progress?.Invoke(line);
                }).ConfigureAwait(false);
        }
        catch (Exception ex) when ((ex is IOException or TimeoutException) && _time.GetUtcNow() >= flight.Deadline)
        {
            throw new InvalidDataException("The detached worker is unreachable after its run deadline.", ex);
        }
        if (state == WorkerGoneMarker)
        {
            // AGT-4749: the gate host restarted or the worker was killed. Nothing
            // will ever write this verdict, so the run ends now, not at its deadline.
            _logger.LogWarning(
                "remote_gate_detached_worker_gone run_id={RunId} host={Host} handoff_fence={Fence} deadline={Deadline}",
                flight.RunId, flight.Host, (flight as IntegrationGateHandoff)?.RefFence, flight.Deadline);
            throw DetachedWorkerLost.Create(flight.RunId, flight.Host);
        }
        if (state != "READY")
        {
            if (state == "LOST" || _time.GetUtcNow() >= flight.Deadline)
                throw new InvalidDataException("The detached integration worker ended without a verdict.");
            return null;
        }
        var local = Path.Combine(_localRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(local);
        try
        {
            // A replacement may first see an already-written verdict after the deadline.
            // Give that verdict one bounded download, then retire the handoff if retrieval fails.
            var transferBudget = TimeSpan.FromMinutes(2);
            var remaining = flight.Deadline - _time.GetUtcNow();
            if (remaining > TimeSpan.Zero && remaining < transferBudget)
                transferBudget = remaining;
            await Scp(options, local, options.Host + ":" + remote + "/response.json", "response.json",
                transferBudget, ct).ConfigureAwait(false);
            var path = Path.Combine(local, "response.json");
            if (new FileInfo(path).Length > 16 * 1024 * 1024)
                throw new InvalidDataException("Remote gate response exceeds the evidence limit.");
            var response = JsonSerializer.Deserialize<RemoteGateResponse>(
                await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false), RemoteBuildTestGateRunner.Json);
            if (response?.Result is null || response.InvocationSha256 != flight.InvocationDigest
                || response.Result.GateId != flight.GateId
                || !string.Equals(response.Result.ExpectedSha, expectedSha, StringComparison.OrdinalIgnoreCase)
                || (PreDevelopBuildGate.IsGreen(response.Result)
                    && !string.Equals(response.Result.TestedSha, expectedSha, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("The detached verdict does not match the integration candidate and plan.");
            if (artifacts is not null)
            {
                await Scp(options, local, options.Host + ":" + remote + "/artifacts", ".",
                    TimeSpan.FromMinutes(5), ct, recursive: true).ConfigureAwait(false);
                artifacts(Path.Combine(local, "artifacts"));
            }
            return AcceptResponse(response, flight.RunId, flight.BundleDigest, options.Host,
                flight.Executor, flight.BundleBytes, TimeSpan.FromMilliseconds(flight.TransferMs))
                with { GateRunId = flight.RunId };
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The detached worker verdict contains invalid JSON.", ex);
        }
        catch (Exception ex) when ((ex is IOException or TimeoutException) && _time.GetUtcNow() >= flight.Deadline)
        {
            throw new InvalidDataException("The detached worker verdict could not be retrieved by its run deadline.", ex);
        }
        finally { DeleteLocalRunFolder(local, Path.GetFileName(local)); }
    }

    internal const string WorkerGoneMarker = "WORKER_GONE";

    /// <summary>
    /// One read of a detached run folder (AGT-4546, AGT-4749). <c>READY</c>: the
    /// verdict exists. <c>LOST</c>: the folder is gone or the worker exited
    /// without a verdict. <see cref="WorkerGoneMarker"/>: no process holds the
    /// worker-start lock, so the worker died with its host, and either it had
    /// started or its launch is older than <paramref name="startGrace"/>. The
    /// probe decides under that lock and leaves a <c>cancel</c> marker, so a
    /// launch that arrives later can never run a worker nobody waits for. No
    /// output means a live worker still holds the lock.
    /// </summary>
    internal static string DetachedProbeCommand(string remote, string progressCommand, TimeSpan startGrace)
    {
        var settle = "if [ -f response.json ]; then echo READY; exit 0; fi; "
            + "launched=$(stat -c %Y heartbeat 2>/dev/null || echo 0); "
            + "if [ -e started ] || [ $(( $(date +%s) - launched )) -ge "
            + (long)startGrace.TotalSeconds + " ]; then touch cancel && echo " + WorkerGoneMarker + "; fi";
        return "if [ ! -d " + Quote(remote) + " ]; then echo LOST; else cd " + Quote(remote)
            + " && { " + progressCommand
            + " if [ -f response.json ]; then echo READY; elif [ -f exited ]; then echo LOST; "
            + "else flock -n worker-start.lock sh -c " + Quote(settle) + " || true; fi; }; fi";
    }

    private RemoteGateOptions CurrentOptions()
        => RemoteGateOptions.Read(_configuration, _section, _capacity, _pinnedHost);

    /// <summary>Asks the worker which run kinds it knows. An older worker refuses the question.</summary>
    private async Task RequireQuickCheckWorkerAsync(RemoteGateOptions options, string cwd, TimeSpan timeout, CancellationToken ct)
    {
        var known = false;
        await Ssh(options, cwd, "test -f " + Quote(options.WorkerPath) + " || exit 1; dotnet " + Quote(options.WorkerPath)
            + " --remote-build-test-gate-worker " + Quote(QuickCheckRuns.KindsProbe) + " 2>/dev/null || true", timeout, ct,
            line => known |= line == QuickCheckRuns.KindLine + QuickCheckRuns.Kind).ConfigureAwait(false);
        if (!known) throw new GateHostTooOldException(options.Host);
    }

    internal void TrackLiveRun(string runId) => LiveRuns.TryAdd(_runs.ProcessInstance + ":" + runId, 0);

    private async Task RefreshHeartbeatAsync(RemoteGateOptions options, string cwd, string remote,
        TimeSpan timeout, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10), _time);
        while (await timer.WaitForNextTickAsync(ct))
        {
            try { await Ssh(options, cwd, "touch -- " + Quote(remote + "/heartbeat"), timeout, ct); }
            catch (Exception exception) when (exception is IOException or TimeoutException)
            {
                _logger.LogWarning(exception, "remote_gate_heartbeat_failed host={Host} run_id={RunId}", options.Host,
                    Path.GetFileName(remote));
            }
        }
    }

    internal async Task CancelOrphanedRunsAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_configuration[$"{_section}:SshHost"])) return;
        var records = _runs.ReadAll().Where(record => record.InstallationId == _runs.InstallationId
            && (record.RetainUntil is null || record.RetainUntil <= _time.GetUtcNow())
            && (record.OwnerProcessInstance == _runs.ProcessInstance
                ? !LiveRuns.ContainsKey(record.OwnerProcessInstance + ":" + record.RunId)
                : !_ownerIsAlive(record))).ToList();
        // AGT-3792: while the gate host is unreachable the orphans wait for the
        // outage probe. One line per outage replaces one warning per run and minute.
        if (records.Count > 0 && _hostHealth?.Current is { } outage)
        {
            if (_orphanSweepDeferredFor != outage.SinceUtc)
            {
                _orphanSweepDeferredFor = outage.SinceUtc;
                _logger.LogInformation(
                    "remote_gate_orphan_cancel_deferred host={Host} runs={Runs} unreachable_since={Since}: "
                    + "the orphan runs are cancelled once the gate host probe answers",
                    CurrentOptions().Host, records.Count, outage.SinceUtc);
            }
            return;
        }
        foreach (var record in records)
        {
            ct.ThrowIfCancellationRequested();
            var age = _time.GetUtcNow() - record.StartedAtUtc;
            var options = CurrentOptions();
            if (!string.Equals(options.Host, record.Host, StringComparison.Ordinal)
                || !string.Equals(options.Root, record.Root, StringComparison.Ordinal)) continue;
            var remote = record.Root + "/" + record.RunId;
            try
            {
                // A response is the worker's terminal fact. The caller that owned
                // it is gone, so there is no verdict to deliver; remove this
                // finished run without asking the worker to cancel again.
                var finished = false;
                await Ssh(options, Path.GetTempPath(), "if [ -f " + Quote(remote + "/response.json")
                    + " ]; then echo REMOTE_GATE_FINISHED; fi", TimeSpan.FromSeconds(10), ct,
                    line => finished |= line == "REMOTE_GATE_FINISHED");
                if (finished)
                {
                    try
                    {
                        await Ssh(options, Path.GetTempPath(), "rm -rf -- " + Quote(remote),
                            TimeSpan.FromSeconds(10), ct);
                    }
                    catch (Exception exception) when (exception is IOException or TimeoutException)
                    {
                        _logger.LogWarning(exception,
                            "remote_gate_finished_orphan_cleanup_failed run_id={RunId} host={Host}",
                            record.RunId, record.Host);
                    }
                    _runs.Remove(record.RunId);
                    _slotUsage.Released(record.RunId);
                    continue;
                }
                var cleanup = CleanupCommand(remote);
                await Ssh(options, Path.GetTempPath(), cleanup, TimeSpan.FromSeconds(50), ct);
                await Ssh(options, Path.GetTempPath(), "test ! -e " + Quote(remote), TimeSpan.FromSeconds(10), ct);
                _runs.Remove(record.RunId);
                _slotUsage.Released(record.RunId);
                _logger.LogWarning(OrphanedRunCancelledEvent,
                    "remote gate run orphaned and cancelled run_id={RunId} host={Host} age_seconds={AgeSeconds}",
                    record.RunId, record.Host, Math.Max(0, age.TotalSeconds));
                var watchPath = record.WatchPath ?? _scanner?.GetWatchPaths()
                    .FirstOrDefault(entry => string.Equals(entry.Name, record.Project, StringComparison.Ordinal))?.Path;
                if (watchPath is not null)
                    _activity?.Append(watchPath, new OrchestratorLogEntry
                    {
                        Ts = _time.GetUtcNow().UtcDateTime,
                        Kind = OrchestratorLogKinds.Action,
                        Topic = "remote-gate-orphan",
                        Summary = "Remote gate run orphaned and cancelled",
                        Reasoning = $"Run {record.RunId} on {record.Host}; age {Math.Max(0, age.TotalSeconds):F0} seconds.",
                    });
            }
            catch (Exception exception) when (exception is IOException or TimeoutException)
            {
                _logger.LogWarning(exception, "remote_gate_orphan_cancel_pending run_id={RunId} host={Host}",
                    record.RunId, record.Host);
                // The host does not answer: the other orphans would fail the same way.
                if (_hostHealth is not null
                    && MonolithTransitionAdapter.GateTransportFailureKind(exception.Message) is not null)
                {
                    _hostHealth.TransportFailed(exception.Message);
                    return;
                }
            }
        }
    }

    internal static RemoteGateRunRegistry CreateDefaultRegistrySafe(TimeProvider time,
        IConfiguration configuration, ILogger<RemoteGateTransport> logger,
        string? installationDirectory = null, string? dataDirectory = null)
    {
        try { return CreateDefaultRegistry(time, configuration, installationDirectory, dataDirectory); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or InvalidOperationException or InvalidDataException)
        {
            logger.LogWarning(exception, "remote_gate_registry_unavailable");
            return RemoteGateRunRegistry.Disabled(time);
        }
    }

    internal static RemoteGateRunRegistry CreateDefaultRegistry(TimeProvider time, IConfiguration configuration,
        string? installationDirectory = null, string? dataDirectory = null)
    {
        // The service working directory belongs to the installation. Prebuilt
        // releases live below changing versioned directories, so BaseDirectory
        // would strand the previous release's run records after an upgrade.
        var configuredRoot = configuration["RemoteGate:InstallationRoot"];
        var installation = Path.GetFullPath(installationDirectory
            ?? (string.IsNullOrWhiteSpace(configuredRoot) ? Directory.GetCurrentDirectory() : configuredRoot));
        var data = dataDirectory ?? LocalStateRoot.Resolve();
        var root = string.IsNullOrWhiteSpace(data) ? installation : data;
        var scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(installation))).ToLowerInvariant();
        var installationId = configuration["RemoteGate:InstallationId"]?.Trim();
        if (string.IsNullOrEmpty(installationId)
            && !string.IsNullOrWhiteSpace(configuration["Connectivity:ManifestPath"]))
        {
            var manifestPath = Path.GetFullPath(configuration["Connectivity:ManifestPath"]!);
            if (File.Exists(manifestPath))
                installationId = AgentStudio.Management.InstallationConnectivityManifest
                    .Parse(File.ReadAllText(manifestPath)).InstallationId;
        }
        if (installationId is not null
            && !Regex.IsMatch(installationId, "^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$"))
            throw new InvalidDataException("Remote gate installation id is invalid.");
        return new RemoteGateRunRegistry(Path.Combine(root, "agentstudio", "remote-gate-runs", scope), time,
            installationId);
    }

    private static bool IsOwnerProcessAlive(RemoteGateRunRecord record)
    {
        if (record.OwnerProcessId <= 0 || record.OwnerProcessStartTicks <= 0) return false;
        try
        {
            using var process = Process.GetProcessById(record.OwnerProcessId);
            return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == record.OwnerProcessStartTicks;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException
            or System.ComponentModel.Win32Exception)
        {
            AgentStudio.Shared.SilentCatch.Note(exception, "remote gate owner process inspection");
            return false;
        }
    }

    private static string CleanupCommand(string remote)
    {
        var path = Quote(remote);
        var lockPath = Quote(remote + "/worker.lock");
        return "if [ -d " + path + " ]; then touch -- " + Quote(remote + "/cancel")
            + "; for i in $(seq 1 45); do [ -d " + path + " ] || exit 0; "
            + "if flock -n " + lockPath + " sh -c " + Quote("rm -rf -- " + path)
            + "; then break; fi; sleep 1; done; fi; test ! -e " + path;
    }

    internal static BuildTestGateResult AcceptResponse(RemoteGateResponse response,
        string runId, string digest, string host, string executor, long bundleBytes,
        TimeSpan transfer, double? readySeconds = null, bool includeReady = false)
    {
        if (response.Version != 1 || response.RunId != runId || response.BundleSha256 != digest)
            throw new InvalidDataException("Remote gate response does not match this invocation and source bundle.");
        return response.Result with
        {
            Executor = "ssh:" + host + "/" + executor,
            Reason = response.Result.Reason
                + $" Source bundle {bundleBytes} bytes transferred in {transfer.TotalSeconds:F1}s."
                + (readySeconds is { } ready ? $" Source ready {ready:F1}s."
                    : includeReady ? " Source ready unavailable." : "")
        };
    }

    internal void ReportWorkerLine(string line, string runId, string host, BuildTestGateRequest request)
    {
        if (line.StartsWith("REMOTE_GATE_PHASE " + runId + " ", StringComparison.Ordinal)
            && line[("REMOTE_GATE_PHASE " + runId + " ").Length..].Split(' ') is [var phase, var elapsed]
            && long.TryParse(elapsed, out var elapsedMs))
            _logger.LogInformation("remote_gate_worker_phase run_id={RunId} host={Host} gate={GateId} expected_sha={ExpectedSha} phase={Phase} worker_elapsed_ms={ElapsedMs}",
                runId, host, request.GateId, request.ExpectedSha, phase, elapsedMs);
        if (line.StartsWith("REMOTE_GATE_CAPACITY_WARNING ", StringComparison.Ordinal))
            _logger.LogWarning("remote_gate_capacity_warning host={Host} {Detail}", host, line);
        if (line == "REMOTE_GATE_ACQUIRED " + runId)
            request.OnMachineGateAcquired?.Invoke();
        if (line.StartsWith("REMOTE_GATE_STAGE " + runId + " ", StringComparison.Ordinal)
            && line[("REMOTE_GATE_STAGE " + runId + " ").Length..].Trim() is { Length: > 0 } stage)
            _slotUsage.StageStarted(runId, GateStageProgress.Label(stage));
        if (line.StartsWith("REMOTE_GATE_SLOT " + runId + " ", StringComparison.Ordinal))
        {
            var usage = line[("REMOTE_GATE_SLOT " + runId + " ").Length..].Split('/');
            if (usage.Length == 2 && int.TryParse(usage[0], out var slot)
                && int.TryParse(usage[1], out var total) && slot >= 0 && total > slot)
            {
                _slotUsage.Acquired(runId, slot, total);
                request.OnMachineGateSlotAcquired?.Invoke(slot, total);
            }
        }
        if (line.StartsWith("REMOTE_GATE_WAITING " + runId + " ", StringComparison.Ordinal))
        {
            var usage = line[("REMOTE_GATE_WAITING " + runId + " ").Length..].Split('/');
            if (usage.Length == 2 && int.TryParse(usage[0], out var busy)
                && int.TryParse(usage[1], out var total) && busy >= 0 && total > 0 && busy <= total)
            {
                _slotUsage.RemoteWaiting(runId, busy, total);
                request.OnMachineGateWaiting?.Invoke();
                request.OnMachineGateSlotWaiting?.Invoke(busy, total);
            }
        }
    }

    /// <summary>
    /// Removes this run's local folder, including the read-only pack files git
    /// writes, without following reparse points. A failure is logged and never
    /// changes the gate result.
    /// </summary>
    internal void DeleteLocalRunFolder(string local, string runId)
    {
        // The only recursively removed local path was constructed from our
        // fixed temp namespace and a generated GUID, never a request path.
        try { _deleteDirectory(local); }
        catch (Exception exception) { _logger.LogWarning(exception, "remote_gate_local_transport_cleanup_failed run_id={RunId}", runId); }
    }

    /// <summary>
    /// Sweeps abandoned run folders at most once per <see cref="SweepInterval"/>
    /// per process. Parallel gates race on the last-sweep ticks, so exactly one
    /// caller sweeps; the others continue immediately.
    /// </summary>
    internal bool TrySweepStaleRunFolders()
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var last = Interlocked.Read(ref _lastSweepTicks);
        if (last != NeverSwept && now.Ticks - last < SweepInterval.Ticks) return false;
        if (Interlocked.CompareExchange(ref _lastSweepTicks, now.Ticks, last) != last) return false;
        try { SweepStaleRunFolders(now); }
        catch (Exception exception) { _logger.LogWarning(exception, "remote_gate_local_transport_sweep_failed"); }
        return true;
    }

    /// <summary>
    /// Deletes direct child directories of the transport root whose name has
    /// the <c>Guid.ToString("N")</c> shape and whose last write is older than
    /// <see cref="StaleRunFolderAge"/>. Dev and Stable share this root, so the
    /// name shape and the age are the only ownership proof; files, other names
    /// and top-level reparse points are never touched.
    /// </summary>
    private void SweepStaleRunFolders(DateTime utcNow)
    {
        if (!Directory.Exists(_localRoot)) return;
        var deadline = utcNow - StaleRunFolderAge;
        var removed = 0;
        var failed = 0;
        foreach (var candidate in Directory.EnumerateDirectories(_localRoot).ToList())
        {
            if (!IsAbandonedRunFolder(candidate, deadline)) continue;
            try
            {
                _deleteDirectory(candidate);
                removed++;
            }
            catch (Exception exception)
            {
                // The other instance sharing this root may have swept it first.
                if (!Directory.Exists(candidate)) removed++;
                else
                {
                    failed++;
                    AgentStudio.Shared.SilentCatch.Note(exception, "remote gate stale run folder sweep");
                }
            }
        }
        _logger.Log(failed > 0 ? LogLevel.Warning : LogLevel.Information,
            "remote_gate_local_transport_sweep removed={Removed} failed={Failed}", removed, failed);
    }

    private static bool IsAbandonedRunFolder(string candidate, DateTime deadline)
    {
        try
        {
            var info = new DirectoryInfo(candidate);
            return IsRunFolderName(info.Name)
                && (info.Attributes & FileAttributes.ReparsePoint) == 0
                && info.LastWriteTimeUtc <= deadline;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The folder vanished or cannot be inspected; it is not a proven
            // abandoned run folder, so it is left alone.
            AgentStudio.Shared.SilentCatch.Note(exception, "remote gate stale run folder inspection");
            return false;
        }
    }

    internal static bool IsRunFolderName(string name)
        => name.Length == 32 && name.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static Task Git(string cwd, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct,
        Action<string>? output = null)
        => RemoteGateProcess.RunAsync("git", args, cwd, timeout, ct, output);

    private static async Task GitPrepared(string cwd, IReadOnlyList<string> args, TimeSpan budget,
        long sourceBytes, string step, CancellationToken ct)
    {
        var elapsed = Stopwatch.StartNew();
        try { await Git(cwd, args, budget, ct); }
        catch (Exception exception) when (exception is IOException or TimeoutException)
        {
            throw new IOException(TransportFailure("git " + step, sourceBytes, elapsed.Elapsed,
                budget, exception.Message), exception);
        }
    }

    internal static TimeSpan TransferBudget(TimeSpan configured, long bytes)
    {
        var payloadSeconds = Math.Min(Math.Ceiling(bytes / (1024d * 1024d)), 3600);
        return TimeSpan.FromSeconds(Math.Max(configured.TotalSeconds, payloadSeconds));
    }

    internal static string TransferFailure(long bytes, TimeSpan elapsed, TimeSpan budget, string cause)
        => TransportFailure("source.bundle transfer", bytes, elapsed, budget, cause);

    private static string TransportFailure(string step, long bytes, TimeSpan elapsed, TimeSpan budget, string cause)
        => FormattableString.Invariant(
            $"Remote gate {step} failed after {elapsed.TotalSeconds:F1}s ({bytes} bytes, budget {budget.TotalSeconds:F0}s): {cause}");

    internal static IReadOnlyList<string> BundleArguments(string repository, string bundle,
        IReadOnlyList<string> knownTips)
    {
        var args = new List<string> { "-C", repository, "-c", "pack.threads=2", "bundle", "create",
            bundle, "refs/heads/gate-subject" };
        foreach (var tip in knownTips)
        {
            args.Add("--not");
            args.Add(tip);
        }
        return args;
    }

    private static async Task<bool> GitIsAncestor(string cwd, string repository, string tip,
        string expected, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            await Git(cwd, ["-C", repository, "merge-base", "--is-ancestor", tip, expected], timeout, ct);
            return true;
        }
        catch (IOException) { return false; }
    }

    internal Task Ssh(RemoteGateOptions options, string cwd, string command,
        TimeSpan timeout, CancellationToken ct, Action<string>? output = null)
        => RunTransportProcess("ssh", SshArguments(options.Host, command), cwd, timeout, ct, output);

    /// <summary>The SSH arguments of every gate transport connection, shared with <see cref="SshGateHostProbe"/>.</summary>
    internal static IReadOnlyList<string> SshArguments(string host, string command)
        => ["-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes",
            "-o", "ConnectTimeout=15", "-o", "ServerAliveInterval=15", "-o", "ServerAliveCountMax=3",
            host, command];

    internal Task Scp(RemoteGateOptions options, string cwd, string source, string target,
        TimeSpan timeout, CancellationToken ct, bool recursive = false)
        => RunTransportProcess("scp", [.. recursive ? ["-r"] : Array.Empty<string>(), "-B", "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes",
            "-o", "ConnectTimeout=15", source, target], cwd, timeout, ct);

    private async Task RunTransportProcess(string fileName, IReadOnlyList<string> args, string cwd,
        TimeSpan timeout, CancellationToken ct, Action<string>? output = null)
    {
        try
        {
            await _runProcess(fileName, args, cwd, timeout, ct, output);
            _slotUsage.Reached();
        }
        catch
        {
            _slotUsage.Failed();
            throw;
        }
    }

    /// <summary>
    /// AGT-5317: the worker ends itself at its own deadline
    /// (<see cref="RemoteGateInvocation.OverallTimeoutSeconds"/>) and writes its
    /// result. The outer <c>timeout</c> follows that deadline plus
    /// <see cref="GateRunDeadlinePolicy.WorkerExitGrace"/>, so it never races the
    /// worker's own end; its KILL follows 20 seconds later, inside the SSH budget
    /// of deadline plus 150 seconds.
    /// </summary>
    internal static string WorkerCommand(string remote, int workerDeadlineSeconds, RemoteGateOptions options)
        => "cd " + Quote(remote) + " && exec flock " + Quote(remote + "/worker.lock")
            + " timeout --signal=TERM --kill-after=20s "
            + GateRunDeadlinePolicy.WorkerOuterLimitSeconds(workerDeadlineSeconds)
            + "s env DOTNET_PROCESSOR_COUNT=" + options.ProcessorCount
            + " dotnet " + Quote(options.WorkerPath)
            + " --remote-build-test-gate-worker " + Quote(remote + "/request.json");

    internal static string Quote(string text) => "'" + text.Replace("'", "'\"'\"'") + "'";
}

internal sealed record RemoteGateOptions(string Host, string WorkerPath, string Root, int ProcessorCount, int GateSlots)
{
    /// <summary>AGT-3866: <c>RemoteGate:CachePruneAgeHours</c>; 0 lets the worker use its default.</summary>
    internal int CachePruneAgeHours { get; init; }

    /// <summary>
    /// AGT-4749: <c>RemoteGate:DetachedWorkerStartGraceSeconds</c> (default 120,
    /// clamped to 15..3600). A detached integration worker that never took its
    /// start lock this long after launch counts as lost. A worker that started
    /// and no longer holds the lock counts as lost at the next probe.
    /// </summary>
    internal TimeSpan DetachedWorkerStartGrace { get; init; } = TimeSpan.FromSeconds(DefaultDetachedWorkerStartGraceSeconds);

    internal const int DefaultDetachedWorkerStartGraceSeconds = 120;

    internal const string PrimarySection = "RemoteGate";

    /// <summary>
    /// Reads the gate host of <paramref name="section"/>. A shard host section
    /// (<c>RemoteGate:ShardHosts:N</c>) names its own <c>SshHost</c> and takes
    /// every other unset value from <c>RemoteGate</c>.
    /// </summary>
    internal static RemoteGateOptions Read(IConfiguration configuration, string section = PrimarySection,
        GateCapacitySettings? capacity = null, string? pinnedHost = null)
    {
        string? Value(string key) => configuration[$"{section}:{key}"] ?? configuration[$"{PrimarySection}:{key}"];
        // An unparsable count is out of range, so it fails closed below.
        int Count(string key, int fallback) => Value(key) is { } raw
            ? int.TryParse(raw, out var value) ? value : -1
            : fallback;
        var host = configuration[$"{section}:SshHost"]?.Trim();
        var worker = Value("WorkerPath")?.Trim();
        var root = (Value("Root") ?? "/var/tmp/agentstudio-remote-gates").TrimEnd('/');
        var processors = Count("ProcessorCount", 2);
        var slots = Count("GateSlots", 1);
        if (capacity is { HasOverride: true })
        {
            var current = capacity.Current();
            processors = current.ProcessorsPerGate;
            slots = current.Slots;
        }
        if (!IsApprovedHost(host)
            || !SafeRemotePath(worker) || !SafeRemotePath(root)
            || root.Split('/', StringSplitOptions.RemoveEmptyEntries).Length < 2
            || processors is < 1 or > 64 || slots is < 1 or > 64)
            throw new InvalidOperationException(
                "Remote gate transport requires RemoteGate:SshHost and an absolute RemoteGate:WorkerPath on an approved remote host; local execution is disabled.");
        if (pinnedHost is not null && !host!.Equals(pinnedHost, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"Remote gate section {section} no longer names the reserved host; the relocated gate is refused.");
        var pruneAge = Count("CachePruneAgeHours", 0);
        var startGrace = Count("DetachedWorkerStartGraceSeconds", DefaultDetachedWorkerStartGraceSeconds);
        return new(host!, worker!, root, processors, slots)
        {
            CachePruneAgeHours = pruneAge is >= 0 and <= 24 * 90 ? pruneAge : 0,
            DetachedWorkerStartGrace = TimeSpan.FromSeconds(startGrace < 0
                ? DefaultDetachedWorkerStartGraceSeconds : Math.Clamp(startGrace, 15, 3600)),
        };
    }

    internal static bool IsApprovedHost(string? host) => host is not null
        && Regex.IsMatch(host, "^[a-zA-Z0-9][a-zA-Z0-9_.@-]{0,254}$")
        && !host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        && !host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
        && !host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase);

    private static bool SafeRemotePath(string? value) => value is not null
        && Regex.IsMatch(value, "^/[a-zA-Z0-9_./-]+$")
        && !value.Split('/').Any(part => part is "." or "..");
}

/// <summary>
/// AGT-4749: a detached integration worker that no process runs any more. The
/// gate host restarted or the worker was killed, and no verdict exists. Like any
/// unusable detached verdict it settles the handoff through rollback or requeue.
/// </summary>
internal static class DetachedWorkerLost
{
    private const string DataKey = "remote-gate-detached-worker-gone";

    internal static InvalidDataException Create(string runId, string host)
    {
        var error = new InvalidDataException(
            $"The detached integration worker for run {runId} on {host} is gone without a verdict: "
            + "no process holds its start lock (the gate host restarted or the worker was killed).");
        error.Data[DataKey] = runId;
        return error;
    }

    internal static bool Is(Exception error) => error.Data.Contains(DataKey);
}

/// <summary>Small bounded transport processes; never used to run a local build or test.</summary>
internal static class RemoteGateProcess
{
    internal static Task RunAsync(string fileName, IReadOnlyList<string> args, string cwd,
        TimeSpan timeout, CancellationToken ct, Action<string>? output = null)
        => RunCoreAsync(fileName, args, cwd, timeout, ct, output, throwOnFailure: true);

    internal static Task<int> RunForExitCodeAsync(string fileName, IReadOnlyList<string> args, string cwd,
        TimeSpan timeout, CancellationToken ct, Action<string>? output = null)
        => RunCoreAsync(fileName, args, cwd, timeout, ct, output, throwOnFailure: false);

    private static async Task<int> RunCoreAsync(string fileName, IReadOnlyList<string> args, string cwd,
        TimeSpan timeout, CancellationToken ct, Action<string>? output, bool throwOnFailure)
    {
        var start = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        // Git output is streamed line by line, so this helper owns the process
        // and opens a boundary span around it instead of using the runner.
        using var gitSpan = GitProcessBoundary.BeginIfGit(start);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(timeout);
        using var process = Process.Start(start) ?? throw new IOException(fileName + " did not start.");
        var diagnostics = new Queue<string>();
        var diagnosticLock = new object();
        async Task Drain(StreamReader reader, bool stdout)
        {
            while (await reader.ReadLineAsync(bounded.Token) is { } line)
            {
                if (stdout) output?.Invoke(line);
                lock (diagnosticLock)
                {
                    diagnostics.Enqueue(line.Length > 2048 ? line[..2048] : line);
                    while (diagnostics.Count > 32) diagnostics.Dequeue();
                }
            }
        }
        var stdout = Drain(process.StandardOutput, true);
        var stderr = Drain(process.StandardError, false);
        try
        {
            await process.WaitForExitAsync(bounded.Token);
            await Task.WhenAll(stdout, stderr).WaitAsync(bounded.Token);
            gitSpan?.Complete(process.ExitCode);
            if (throwOnFailure && process.ExitCode != 0)
                throw new IOException(fileName + " exited " + process.ExitCode + ": " + string.Join("\n", diagnostics));
            return process.ExitCode;
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception exception) { AgentStudio.Shared.SilentCatch.Note(exception, "remote gate transport child cleanup"); }
            try { await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (Exception exception) { AgentStudio.Shared.SilentCatch.Note(exception, "remote gate transport pipe drain"); }
            if (!ct.IsCancellationRequested && bounded.IsCancellationRequested)
                throw new TimeoutException(fileName + " exceeded its remote gate transport budget.");
            throw;
        }
    }
}
