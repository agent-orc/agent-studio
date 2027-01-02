using AgentStudio.CliHosting;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentRunner.Execution;
using AgentRunner.WorkContainers;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

/// <summary>One registered gate role, with one disposable namespace per fenced claim.</summary>
public sealed class RemoteGateDaemon
{
    private readonly RunnerOptions _options;
    private readonly TaskServerClient _client;
    private readonly Action<string> _log;
    private readonly SemaphoreSlim _claimFiles = new(1, 1);
    private readonly Func<RemoteReviewWorkspace, string, Task<bool>> _cleanup;

    public RemoteGateDaemon(RunnerOptions options, TaskServerClient client, Action<string> log)
        : this(options, client, log, (workspace, attemptId) => workspace.CleanupAsync(attemptId))
    {
    }

    internal RemoteGateDaemon(RunnerOptions options, TaskServerClient client, Action<string> log,
        Func<RemoteReviewWorkspace, string, Task<bool>> cleanup)
    {
        _options = options;
        _client = client;
        _log = log;
        _cleanup = cleanup;
    }

    private sealed record GateFlight(GateClaimResponse Claim, string Path, Task Work);

    public async Task RunAsync(CancellationToken shutdown)
    {
        await using var sourceMaintenance = HostSourceCacheMaintenance.StopWithDaemon();
        var diskAdmission = new RunnerDiskAdmission(_options);
        var telemetry = new HostTelemetrySampler(_options, log: _log);
        await _client.RegisterAsync(_options.RunnerName, "gate-executor", shutdown);
        await RecoverPreviousClaimAsync(shutdown);
        long generation = 0;
        var nextAdvertisement = DateTime.MinValue;
        GateFlight?[] flights = new GateFlight?[2];
        var paths = ClaimPaths(_options.StateDir);
        try
        {
            while (!shutdown.IsCancellationRequested)
            {
                try
                {
                    for (var slot = 0; slot < flights.Length; slot++)
                    {
                        if (flights[slot] is { } completed && completed.Work.IsCompleted)
                        {
                            // Observe a fault once, then recover its durable claim on the next poll.
                            flights[slot] = null;
                            await completed.Work;
                        }
                        if (flights[slot] is null && File.Exists(paths[slot]))
                            await RecoverClaimFileAsync(paths[slot], shutdown);
                    }
                    if (_options.HostAdapter && HostRoleDrainControl.ReadRequest(_options.StateDir, "gate") is { } drain)
                    {
                        // This poll owns the claim request. It can acknowledge zero only after
                        // any in-flight request, execution and durable cleanup have finished.
                        var occupied = 0;
                        for (var slot = 0; slot < flights.Length; slot++)
                        {
                            if (flights[slot] is not null || File.Exists(paths[slot]))
                                occupied++;
                        }
                        HostRoleDrainControl.Acknowledge(_options.StateDir, "gate", drain, occupied);
                        if (occupied == 0 && !drain.Standby) return;
                        await DelayPollAsync(shutdown);
                        continue;
                    }
                    if (DateTime.UtcNow >= nextAdvertisement)
                    {
                        await _client.AdvertiseCapabilitiesAsync(
                            RunnerCapabilityProbe.Advertise(_options, gitPushReady: false),
                            RunnerCapabilityProbe.Telemetry(telemetry.SampleNow(0)), ++generation, shutdown);
                        nextAdvertisement = DateTime.UtcNow.AddMinutes(1);
                    }
                    var disk = diskAdmission.Observe();
                    if (disk.Level == HostDiskPressureLevel.Critical)
                    {
                        _log($"gate claim paused on {_options.Hostname}: {disk.Reason}");
                        await DelayPollAsync(shutdown);
                        continue;
                    }
                    if (!AgentStudio.OrchestrationDecisions.PostMergeSchedulingPolicy.MayClaim(
                        flights[0] is not null, flights[1] is not null))
                    {
                        await DelayPollAsync(shutdown);
                        continue;
                    }
                    var claim = await _client.ClaimGateAsync(new GateClaimRequest(
                        _options.RunnerId, _client.RunnerInstanceId, 1, _options.TtlSeconds,
                        ExcludePostMerge: flights.Any(flight => flight?.Claim.Subject?.Kind == GateSubjectKinds.PostMerge)), shutdown);
                    if (claim.Status == "claimed" && claim.Subject is not null
                        && claim.Attempt is not null && claim.Lease is not null)
                    {
                        var slot = claim.Subject.Kind == GateSubjectKinds.PostMerge ? 1 : 0;
                        if (flights[slot] is not null) slot = 1 - slot;
                        // Authority settlement can precede local completion. Persist a
                        // successor separately and serialize lanes that cannot share.
                        var predecessor = flights.FirstOrDefault(flight => flight is not null
                            && !AgentStudio.OrchestrationDecisions.PostMergeSchedulingPolicy.MayShareGateLane(
                                flight.Claim.Subject!.Kind, claim.Subject.Kind));
                        await SaveClaimAsync(claim, paths[slot]);
                        flights[slot] = new(claim, paths[slot], ExecuteClaimAsync(claim, paths[slot], predecessor, shutdown));
                    }
                    else
                        await DelayPollAsync(shutdown);
                }
                catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    _log($"gate poll failed: {exception.GetType().Name}: {exception.Message}");
                    try { await DelayPollAsync(shutdown); }
                    catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { break; }
                }
            }
        }
        finally
        {
            foreach (var flight in flights)
            {
                if (flight is null) continue;
                try { await flight.Work; }
                catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
                {
                    // The persisted claim remains available for restart recovery.
                }
                catch (Exception exception)
                {
                    _log($"gate {flight.Claim.Subject!.Kind} flight failed during shutdown: {exception.GetType().Name}: {exception.Message}");
                }
            }
        }
    }

    private async Task ExecuteClaimAsync(GateClaimResponse claim, string path, GateFlight? predecessor, CancellationToken ct)
    {
        async Task WaitForPredecessor(CancellationToken token)
        {
            if (predecessor is null) return;
            try { await predecessor.Work.WaitAsync(token); }
            catch (Exception exception) when (!token.IsCancellationRequested && predecessor.Work.IsCompleted)
            {
                // A settled predecessor can fault during local cleanup. Recover its
                // durable claim before this independently leased successor proceeds.
                _log($"gate predecessor attempt={predecessor.Claim.Attempt!.AttemptId} ended with {exception.GetType().Name}: {exception.Message}; recovering before attempt={claim.Attempt!.AttemptId}");
            }
            await RecoverClaimFileAsync(predecessor.Path, token, predecessor.Claim.Lease!.LeaseId);
        }
        var executor = claim.Subject!.Kind == GateSubjectKinds.PostMerge ? PostMergeExecutor : OrdinaryExecutor;
        bool clean;
        if (executor is not null)
        {
            await WaitForPredecessor(ct);
            clean = await executor(claim, ct);
        }
        else
        {
            // Start lease renewal and the overall deadline before waiting for
            // local settlement, while leaving the new claim unmaterialized.
            Func<CancellationToken, Task>? wait = predecessor is null ? null : WaitForPredecessor;
            clean = await ExecuteAsync(claim.Subject, claim.Attempt!, claim.Lease!, ct, wait);
        }
        if (!clean) return;
        await _claimFiles.WaitAsync();
        try { File.Delete(path); }
        finally { _claimFiles.Release(); }
    }

    private async Task SaveClaimAsync(GateClaimResponse claim, string path)
    {
        await _claimFiles.WaitAsync();
        try { SaveClaim(claim, path); }
        finally { _claimFiles.Release(); }
    }

    private static string OrdinaryClaimPath(string stateDir) => Path.Combine(stateDir, "gate-claim.json");
    internal static string[] ClaimPaths(string stateDir)
        => [OrdinaryClaimPath(stateDir), Path.Combine(stateDir, "gate-post-merge-claim.json")];

    internal Func<GateClaimResponse, CancellationToken, Task<bool>>? OrdinaryExecutor { get; init; }
    internal Func<GateClaimResponse, CancellationToken, Task<bool>>? PostMergeExecutor { get; init; }
    internal Func<CancellationToken, Task>? PollDelay { get; init; }

    private Task DelayPollAsync(CancellationToken ct) => PollDelay?.Invoke(ct)
        ?? Task.Delay(TimeSpan.FromSeconds(Math.Max(1, _options.PollSeconds)), ct);

    internal Func<HttpClient>? PostMergeClientFactory { get; init; }
    internal string? PostMergeGateLockPrefix { get; init; }

    internal TimeSpan RenewInterval { get; set; } = TimeSpan.FromSeconds(20);

    private void SaveClaim(GateClaimResponse claim, string? path = null)
    {
        path ??= OrdinaryClaimPath(_options.StateDir);
        Directory.CreateDirectory(_options.StateDir);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(claim));
        File.Move(temporary, path, overwrite: true);
    }

    internal Task RecoverPreviousClaimAsync(CancellationToken ct) => RecoverClaimFileAsync(OrdinaryClaimPath(_options.StateDir), ct);

    internal static GateClaimResponse? ReadPersistedClaim(string path)
    {
        try
        {
            var claim = JsonSerializer.Deserialize<GateClaimResponse>(File.ReadAllText(path));
            if (claim?.Subject is null || claim.Attempt is null || claim.Lease is null)
                throw new InvalidDataException("Persisted gate claim is incomplete.");
            return claim;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private async Task RecoverClaimFileAsync(string path, CancellationToken ct, string? expectedLeaseId = null)
    {
        await _claimFiles.WaitAsync(ct);
        try { await RecoverClaimFileCoreAsync(path, ct, expectedLeaseId); }
        finally { _claimFiles.Release(); }
    }

    private async Task RecoverClaimFileCoreAsync(string path, CancellationToken ct, string? expectedLeaseId)
    {
        var claim = ReadPersistedClaim(path);
        if (claim is null) return;
        // A freed slot may already contain its next claim. A predecessor only
        // recovers its own lease, never the new flight that reused the path.
        var lease = claim.Lease!;
        var subject = claim.Subject!;
        var attempt = claim.Attempt!;
        if (expectedLeaseId is not null && lease.LeaseId != expectedLeaseId) return;
        var status = await _client.GetGateStatusAsync(subject.SubjectId, ct);
        var previous = status?.Attempts.FirstOrDefault(item => item.AttemptId == attempt.AttemptId);
        if (previous is null || (GateStates.IsTerminal(previous.State)
            && previous.CleanedAt is not null))
        {
            ReleasePhysicalGate(lease);
            File.Delete(path);
            return;
        }
        var syntheticSubject = new ReviewSubjectDto(subject.SubjectId,
            subject.TaskId, subject.SourceRunId, subject.RepositoryId,
            subject.RepositoryUrl, subject.ExpectedSha, subject.ResultRef,
            subject.SourceBundleArtifactId, subject.SourceBundleSha256, null,
            subject.PolicyHash, new ReviewPlanDto([], []), subject.CreatedAt);
        var syntheticLease = new ReviewLeaseDto(lease.LeaseId, lease.AttemptId,
            subject.SubjectId, lease.ExecutorId, lease.InstanceId, lease.HostId,
            lease.Fence, lease.AcquiredAt, lease.ExpiresAt, "active",
            lease.ResourceNamespace, lease.PortBase, lease.AuthorityEpoch);
        var workspace = new RemoteReviewWorkspace(_options, syntheticSubject, syntheticLease, _log);
        ReleasePhysicalGate(lease);
        await CliProcessReaper.ReapWorkspaceAsync(workspace.AttemptRoot,
            attempt.AttemptId, _log, ct);
        if (!await workspace.CleanupAsync(attempt.AttemptId))
            throw new IOException("Previous gate namespace could not be removed.");
        if (lease.PhysicalGrant is null && (GateStates.IsTerminal(previous.State)
            || status!.Attempts.Any(item => item.AttemptNumber > previous.AttemptNumber)))
        {
            File.Delete(path);
            return;
        }
        await _client.ConfirmGateContainmentAsync(attempt.AttemptId,
            new GateContainmentRequest(_options.RunnerId, _client.RunnerInstanceId,
                lease.HostId, lease.Fence, lease.ResourceNamespace,
                NoProcesses: true, WorkspaceRemoved: true), ct);
        File.Delete(path);
    }

    /// <summary>AGT-5038: the verification attempt names its executor and capability before its commands run.</summary>
    private async Task RecordExecutionChoiceAsync(GateLease lease, CancellationToken ct)
        => await new AttemptExecutionChoiceRecorder(_options.StateDir, _log).RecordBeforeLaunchAsync(
            AttemptExecutionRoles.Verification, new AttemptExecutionKey(lease.AttemptId, lease.LeaseId, lease.Fence),
            chosenAt => AttemptExecutionChoices.ForDaemonWorker(AttemptContainmentCapability.Decide(_options), chosenAt),
            (choice, token) => _client.RecordGateExecutionChoiceAsync(lease.AttemptId,
                new AttemptExecutionChoiceRequest(lease.ExecutorId, lease.InstanceId, lease.LeaseId, lease.Fence, choice),
                token), ct);

    internal static string PhysicalWorkerDirectory(string stateDir, GateLease lease)
        => Path.Combine(stateDir, "gate-workers", WorkerCgroup.Sanitize(lease.AttemptId) + "-" + lease.Fence);

    private void ReleasePhysicalGate(GateLease lease)
    {
        if (lease.PhysicalGrant is not { } grant) return;
        var directory = PhysicalWorkerDirectory(_options.StateDir, lease);
        WorkerCgroup.LogPhysical(directory, grant, _log);
        WorkerCgroup.ReleasePhysical(directory, grant, _log);
        if (Directory.Exists(directory)) Directory.Delete(directory);
    }

    internal async Task<bool> ExecuteAsync(GateSubject subject, GateAttempt attempt, GateLease lease, CancellationToken shutdown,
        Func<CancellationToken, Task>? beforeMaterialize = null)
    {
        var authority = new GateAuthority(lease.ExecutorId, lease.InstanceId, lease.LeaseId,
            lease.Fence, lease.AuthorityEpoch);
        // A verification bundle subject materializes only from the bundle the
        // gate authority serves, never from a repository fetch.
        var bundle = subject.Bundle;
        var reviewSubject = new ReviewSubjectDto(subject.SubjectId, subject.TaskId, subject.SourceRunId,
            subject.RepositoryId, bundle is null ? subject.RepositoryUrl : null, subject.ExpectedSha,
            subject.ResultRef, bundle is null ? subject.SourceBundleArtifactId : "gate-bundle",
            bundle?.Sha256 ?? subject.SourceBundleSha256, null, subject.PolicyHash,
            new ReviewPlanDto([], []), subject.CreatedAt);
        var reviewLease = new ReviewLeaseDto(lease.LeaseId, lease.AttemptId, attempt.SubjectId,
            lease.ExecutorId, lease.InstanceId, lease.HostId, lease.Fence, lease.AcquiredAt,
            lease.ExpiresAt, "active", lease.ResourceNamespace, lease.PortBase, lease.AuthorityEpoch);
        var workspace = new RemoteReviewWorkspace(_options, reviewSubject, reviewLease, _log);
        long? bundleBytes = null;
        if (bundle is not null)
            workspace.BundleDownload = async token =>
            {
                byte[] content;
                try { content = await _client.DownloadGateBundleAsync(bundle, token); }
                catch (Exception exception) when (exception is InvalidDataException or TaskServerException)
                {
                    throw new ReviewInfrastructureException("SnapshotUnavailable",
                        "Gate bundle download failed: " + exception.Message);
                }
                bundleBytes = content.LongLength;
                return content;
            };
        var evidence = new List<GateCommandEvidence>();
        var actualSha = subject.ExpectedSha;
        var tree = string.Empty;
        var dirtyBefore = false;
        var dirtyAfter = false;
        var failure = (string?)null;
        var cleanup = "clean";
        WorkerCgroup? cgroup = null;
        var interruptedByShutdown = false;
        using var overall = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        overall.CancelAfter(TimeSpan.FromSeconds(subject.Plan.OverallTimeoutSeconds));
        using var authorityLifetime = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        using var leaseLoss = CancellationTokenSource.CreateLinkedTokenSource(overall.Token, authorityLifetime.Token);
        var renewer = RenewUntilDoneAsync(attempt.AttemptId, authority, lease.ExpiresAt, authorityLifetime);
        try
        {
            if (beforeMaterialize is not null) await beforeMaterialize(leaseLoss.Token);
            if (lease.PhysicalGrant is { } grant)
                cgroup = WorkerCgroup.PreparePhysical(_options, PhysicalWorkerDirectory(_options.StateDir, lease), grant, _log);
            await RecordExecutionChoiceAsync(lease, leaseLoss.Token);
            await _client.AdvanceGateAsync(attempt.AttemptId,
                new GatePhaseRequest(authority, GateStates.Materializing), leaseLoss.Token);
            // The frozen commands must still hash to the subject digest before
            // any source is materialized or any command runs.
            if (GateRules.PlanDigestViolation(subject) is { } planViolation)
                throw new ReviewInfrastructureException("SnapshotUnavailable", planViolation);
            var proof = await workspace.PrepareAsync(_client, leaseLoss.Token,
                subject.Plan.SourcePaths);
            actualSha = proof.ActualHead;
            tree = proof.TreeHash;
            dirtyBefore = proof.DirtyBefore;
            var objectType = await ProcessRunner.RunAsync("git", ["cat-file", "-t", "HEAD"],
                workspace.RepositoryPath, environment: workspace.ProcessEnvironment(),
                clearEnvironment: true, ct: leaseLoss.Token);
            if (!objectType.Success || objectType.StdOut.Trim() != "commit")
                throw new ReviewInfrastructureException("SnapshotUnavailable", "Gate source is not a commit object.");
            if (subject.Plan.PostMerge is null)
                await _client.AdvanceGateAsync(attempt.AttemptId,
                    new GatePhaseRequest(authority, GateStates.Running), leaseLoss.Token);
            foreach (var command in subject.Plan.Commands)
            {
                var start = DateTime.UtcNow;
                using var commandDeadline = CancellationTokenSource.CreateLinkedTokenSource(leaseLoss.Token);
                commandDeadline.CancelAfter(TimeSpan.FromSeconds(command.TimeoutSeconds));
                var workDir = Path.GetFullPath(Path.Combine(workspace.RepositoryPath,
                    subject.Plan.WorkingSubdirectory, command.WorkingSubdirectory));
                var root = Path.GetFullPath(workspace.RepositoryPath)
                    .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (workDir != workspace.RepositoryPath && !workDir.StartsWith(root, StringComparison.Ordinal))
                    throw new ReviewInfrastructureException("ToolFailure", "Gate command working directory escapes its workspace.");
                ProcessResult result;
                FullCheckReport? report = null;
                try
                {
                    if (subject.Plan.PostMerge is { } postMerge)
                    {
                        using var machineSlot = await new AgentStudio.Pipeline.MachineGateSlots(
                            PostMergeGateLockPrefix ?? Path.Combine(Path.GetTempPath(), "agentstudio-build-test-gate"))
                            .AcquireAsync(postMerge.GateSlots, TimeSpan.FromMinutes(2), null,
                                commandDeadline.Token, AgentStudio.Pipeline.GateDurationClass.Long);
                        if (machineSlot is null) throw new ReviewInfrastructureException("ToolFailure", "Post-merge gate slot queue budget expired.");
                        using var http = PostMergeClientFactory?.Invoke() ?? PostMergeHostScheduler.CreateClient(_options, _client.ClientId);
                        var options = new PostMergeRunOptions(postMerge.Project, workspace.RepositoryPath,
                            http.BaseAddress!.ToString(), postMerge.Branch, "origin", "", postMerge.Kind,
                            6, TimeSpan.Zero, 1, [], false)
                        { GateExecution = true, PinnedTipSha = subject.ExpectedSha, RunId = subject.SubjectId, RecordSkips = false };
                        using var gateOutput = new PostMergeOutput();
                        var worker = new PostMergeRunCommand(options, gateOutput, TimeProvider.System, http, hostOptions: _options)
                        {
                            PhysicalCgroup = cgroup,
                            PhysicalGrant = lease.PhysicalGrant,
                            BeforeTests = async token => { await _client.AdvanceGateAsync(attempt.AttemptId,
                                new GatePhaseRequest(authority, GateStates.Running), token); },
                        };
                        var exit = await worker.ExecuteAsync(commandDeadline.Token);
                        result = new ProcessResult(exit, gateOutput.ToString(), "");
                    }
                    else
                    {
                        var environment = workspace.ProcessEnvironment();
                        var prefix = "studio-full-" + Guid.NewGuid().ToString("N");
                        var directory = Path.GetTempPath();
                        var arguments = command.Arguments.ToArray();
                        var suite = subject.Kind is GateSubjectKinds.Batch or GateSubjectKinds.Promotion
                            && arguments is ["-lc", var shell] ? FullCheckReport.SuiteFor(shell) : null;
                        if (suite is not null)
                        {
                            var variables = new Dictionary<string, string?>(environment, StringComparer.OrdinalIgnoreCase);
                            arguments[1] = FullCheckInstrumentation.Instrument(arguments[1], directory, prefix, variables);
                            environment = variables;
                        }
                        result = cgroup is not null && lease.PhysicalGrant is { } appliedGrant
                            ? await cgroup.RunPhysicalAsync(appliedGrant, command.FileName, arguments,
                                workDir, environment, commandDeadline.Token)
                            : await ProcessRunner.RunAsync(command.FileName, arguments, workDir,
                                environment: environment, clearEnvironment: true, isolateProcessGroup: true,
                                ct: commandDeadline.Token);
                        if (suite is not null)
                            report = FullCheckReport.Collect(suite, directory, prefix, FullCheckReport.IsFrontend(arguments[1]));
                    }
                }
                catch (OperationCanceledException) when (!leaseLoss.IsCancellationRequested)
                {
                    evidence.Add(new GateCommandEvidence(command.StepId, null, true,
                        Convert.ToHexString(SHA256.HashData(Array.Empty<byte>())).ToLowerInvariant(),
                        "command deadline exceeded", start, DateTime.UtcNow));
                    failure = GateFailureClasses.ExecutionTimeout;
                    break;
                }
                var output = result.StdOut + "\n" + result.StdErr;
                var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(output))).ToLowerInvariant();
                var excerpt = BoundedUtf8Tail(output, subject.Plan.MaxOutputBytes);
                evidence.Add(new GateCommandEvidence(command.StepId, result.ExitCode, false,
                    digest, excerpt, start, DateTime.UtcNow) { Report = report });
                if (!result.Success)
                {
                    failure = result.ExitCode is 126 or 127
                        ? GateFailureClasses.ToolFailure : GateFailureClasses.ProductFailure;
                    break;
                }
            }
            var final = await ProcessRunner.RunAsync("git", ["status", "--porcelain", "--untracked-files=all"],
                workspace.RepositoryPath, environment: workspace.ProcessEnvironment(),
                clearEnvironment: true, ct: leaseLoss.Token);
            if (!final.Success) throw new ReviewInfrastructureException("ToolFailure", "Gate final dirty proof failed.");
            dirtyAfter = !string.IsNullOrWhiteSpace(final.StdOut);
            var finalHead = await ProcessRunner.RunAsync("git", ["rev-parse", "HEAD"],
                workspace.RepositoryPath, environment: workspace.ProcessEnvironment(),
                clearEnvironment: true, ct: leaseLoss.Token);
            var finalTree = await ProcessRunner.RunAsync("git", ["rev-parse", "HEAD^{tree}"],
                workspace.RepositoryPath, environment: workspace.ProcessEnvironment(),
                clearEnvironment: true, ct: leaseLoss.Token);
            if (!finalHead.Success || !finalTree.Success
                || !string.Equals(finalHead.StdOut.Trim(), subject.ExpectedSha, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(finalTree.StdOut.Trim(), tree, StringComparison.OrdinalIgnoreCase))
            {
                dirtyAfter = true;
                failure = GateFailureClasses.ToolFailure;
                _log($"gate subject changed during execution attempt={attempt.AttemptId}");
            }
        }
        catch (PhysicalLaunchException exception)
        {
            _client.HoldPhysicalLaunch(exception.Grant.AllocationVersion, exception.Message);
            failure = GateFailureClasses.ToolFailure;
        }
        catch (ReviewInfrastructureException exception)
        {
            failure = exception.Classification switch
            {
                "SnapshotUnavailable" or "SourceBundleDigestMismatch" or "ShaMismatch" or "RepositoryMismatch"
                    => GateFailureClasses.SnapshotUnavailable,
                _ => GateFailureClasses.ToolFailure,
            };
            _log($"gate infrastructure failure attempt={attempt.AttemptId}: {exception.Message}");
        }
        catch (OperationCanceledException) when (!shutdown.IsCancellationRequested)
        {
            failure = authorityLifetime.IsCancellationRequested && !overall.IsCancellationRequested
                ? GateFailureClasses.LostLease : GateFailureClasses.ExecutionTimeout;
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
            interruptedByShutdown = true;
        }
        catch (Exception) when (shutdown.IsCancellationRequested)
        {
            interruptedByShutdown = true;
        }
        catch (Exception exception)
        {
            failure = RunnerDiskWriteFailure.IsDiskFull(exception)
                ? GateFailureClasses.DiskFull : GateFailureClasses.ToolFailure;
            _log($"gate tool failure attempt={attempt.AttemptId}: {exception.GetType().Name}: {exception.Message}");
        }
        finally
        {
            if (!interruptedByShutdown && !shutdown.IsCancellationRequested)
            {
                try
                {
                    var status = await _client.GetGateStatusAsync(subject.SubjectId, shutdown);
                    var phase = status?.Attempts.LastOrDefault(item => item.AttemptId == attempt.AttemptId)?.State;
                    if (phase is GateStates.Claimed or GateStates.Materializing or GateStates.Running)
                        await _client.AdvanceGateAsync(attempt.AttemptId,
                            new GatePhaseRequest(authority, GateStates.Reporting), shutdown);
                    await _client.AdvanceGateAsync(attempt.AttemptId,
                        new GatePhaseRequest(authority, GateStates.Cleaning), shutdown);
                }
                catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
                {
                    interruptedByShutdown = true;
                }
                catch (Exception exception)
                {
                    _log($"gate cleanup phase pending attempt={attempt.AttemptId}: {exception.Message}");
                }
            }
            if (!interruptedByShutdown && !shutdown.IsCancellationRequested)
            {
                try
                {
                    ReleasePhysicalGate(lease);
                    if (!await _cleanup(workspace, attempt.AttemptId))
                        cleanup = "failed";
                }
                catch (Exception exception)
                {
                    if (exception is PhysicalLaunchException launchFailure)
                        _client.HoldPhysicalLaunch(launchFailure.Grant.AllocationVersion, launchFailure.Message);
                    cleanup = "failed";
                    _log($"gate cleanup failed attempt={attempt.AttemptId}: {exception.Message}");
                }
            }
        }

        // Phase writes and the report remain fenced. A restart of the Task Server
        // may interrupt a request; retry only while the lease is still current.
        try
        {
            if (interruptedByShutdown || shutdown.IsCancellationRequested) return false;
            var status = await _client.GetGateStatusAsync(subject.SubjectId, shutdown);
            if (status is null) return false;
            var phase = status.Attempts.LastOrDefault(item => item.AttemptId == attempt.AttemptId)?.State;
            var phases = new[] { GateStates.Claimed, GateStates.Materializing,
                GateStates.Running, GateStates.Reporting, GateStates.Cleaning };
            var currentIndex = Array.IndexOf(phases, phase);
            for (var index = currentIndex + 1; index < phases.Length; index++)
            {
                if (currentIndex < 0) break;
                var next = phases[index];
                if (next == GateStates.Running && failure is not null && evidence.Count == 0)
                    continue;
                await _client.AdvanceGateAsync(attempt.AttemptId,
                    new GatePhaseRequest(authority, next), shutdown);
            }
            shutdown.ThrowIfCancellationRequested();
            var outcome = failure == GateFailureClasses.ProductFailure
                ? GateStates.ProductFailed : failure is null ? GateStates.Passed : GateStates.InfraFailed;
            var report = new GateReport(outcome, failure, actualSha, tree, dirtyBefore, dirtyAfter,
                evidence, $"{lease.HostId}:{RuntimeInformation.OSDescription}",
                RuntimeInformation.FrameworkDescription, evidence.Select(item => item.OutputSha256).ToArray(),
                [], cleanup,
                GateSubjectKinds.IsVerification(subject.Kind)
                    ? new GateSubjectProof(GateRules.PlanHash(subject.Plan), subject.PolicyHash, actualSha,
                        bundle?.Sha256, bundle is null ? null : bundleBytes ?? bundle.SizeBytes)
                    : null);
            await _client.ReportGateAsync(attempt.AttemptId,
                new SubmitGateReportRequest(authority, report), shutdown);
            return cleanup == "clean";
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception)
        {
            _log($"gate report pending attempt={attempt.AttemptId}: {exception.Message}");
            return false;
        }
        finally
        {
            authorityLifetime.Cancel();
            try { await renewer; } catch (OperationCanceledException) { }
        }
    }

    private async Task RenewUntilDoneAsync(string attemptId, GateAuthority authority,
        DateTime initialExpiry, CancellationTokenSource execution)
    {
        var expiry = initialExpiry;
        while (!execution.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(RenewInterval, execution.Token);
                var lease = await _client.RenewGateAsync(attemptId,
                    new GateRenewRequest(authority, _options.TtlSeconds), execution.Token);
                expiry = lease.ExpiresAt;
            }
            catch (OperationCanceledException) when (execution.IsCancellationRequested) { return; }
            catch (TaskServerException exception) when (exception.ErrorCode == "stale-gate-fence")
            {
                execution.Cancel();
                return;
            }
            catch (Exception exception)
            {
                _log($"gate lease renewal failed attempt={attemptId}: {exception.Message}");
                if (DateTime.UtcNow >= expiry) { execution.Cancel(); return; }
            }
        }
    }

    private sealed class PostMergeOutput : TextWriter
    {
        private readonly StringBuilder _tail = new();
        private readonly object _gate = new();
        public override Encoding Encoding => Encoding.UTF8;
        public override void WriteLine(string? value)
        {
            lock (_gate)
            {
                var line = value ?? "";
                _tail.AppendLine(line.Length > 32768 ? line[^32768..] : line);
                if (_tail.Length > 32768) _tail.Remove(0, _tail.Length - 32768);
            }
        }
        public override string ToString() { lock (_gate) return _tail.ToString(); }
    }

    private static string BoundedUtf8Tail(string output, int maximumBytes)
    {
        if (Encoding.UTF8.GetByteCount(output) <= maximumBytes) return output;
        var low = 0;
        var high = Math.Min(output.Length, maximumBytes);
        while (low < high)
        {
            var count = (low + high + 1) / 2;
            if (Encoding.UTF8.GetByteCount(output.AsSpan(output.Length - count)) <= maximumBytes)
                low = count;
            else high = count - 1;
        }
        return output[^low..];
    }
}
