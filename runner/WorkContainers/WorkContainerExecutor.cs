using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AgentRunner.WorkContainers;

public sealed record WorkContainerTimings(
    double? ImagePullMs,
    double? GrantToFirstCommandMs,
    double? MaterializeMs,
    double? CommandMs,
    double WallMs,
    double? PreparationMs = null);

/// <summary>
/// Durable evidence for one attempt: admission, limits, image, exact SHA,
/// cache state, timings, the flushed log, and verified cleanup.
/// </summary>
public sealed record WorkContainerReceipt(
    string HostId,
    string Role,
    string AttemptId,
    string LeaseId,
    long Fence,
    string Image,
    string ContainerName,
    string Outcome,
    string Reason,
    int? ExitCode,
    WorkContainerLimits? Limits,
    WorkContainerTimings Timings,
    IReadOnlyDictionary<string, string> Cache,
    bool ShaVerified,
    string? LogPath,
    bool CleanupVerified,
    IReadOnlyList<string> CleanupResidue,
    DateTime StartedAtUtc,
    DateTime FinishedAtUtc,
    string? CredentialRevocationStatus = null,
    string? SecretDeletionStatus = null,
    string? CredentialIssuanceId = null,
    int CredentialRefreshCount = 0,
    string? ExactSha = null,
    WorkContainerSourceLineage? SourceLineage = null,
    IReadOnlyDictionary<string, long>? AllocatedBytes = null,
    string? RejectedMirrorGeneration = null,
    int? SeedVersion = null);

public sealed record WorkReconciliationAction(string Kind, string Name, string AttemptId, long Fence, string Action, string Reason);

/// <summary>Host memory facts for the AGT-3019 memory floor.</summary>
public sealed record HostMemory(long AvailableBytes, long TotalBytes)
{
    public static HostMemory Read()
    {
        long available = 0, total = 0;
        if (File.Exists("/proc/meminfo"))
        {
            foreach (var line in File.ReadLines("/proc/meminfo"))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2 || !long.TryParse(parts[1], out var kib)) continue;
                if (parts[0] == "MemAvailable:") available = kib * 1024;
                else if (parts[0] == "MemTotal:") total = kib * 1024;
            }
        }
        else
        {
            var info = GC.GetGCMemoryInfo();
            total = info.TotalAvailableMemoryBytes;
            available = Math.Max(0, total - info.MemoryLoadBytes);
        }
        return new HostMemory(available, total);
    }
}

/// <summary>
/// Coordinates one fresh Linux work container per claimed attempt:
/// pre-admission, image presence, admission under the host grant lock,
/// attempt volume and container creation, run, log flush, removal, and
/// verified cleanup. Restart reconciliation removes everything that does not
/// belong to a live lease and fence.
/// </summary>
public sealed class WorkContainerExecutor(
    IWorkContainerRuntime runtime,
    WorkContainerSettings settings,
    Func<HostMemory>? readMemory = null,
    TimeProvider? clock = null,
    Action<string>? log = null,
    IWorkContainerCredentialSource? credentials = null,
    Func<WorkContainerAttempt, string, int, CancellationToken, Task>? reportStarted = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly Func<HostMemory> _readMemory = readMemory ?? HostMemory.Read;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Action<string> _log = log ?? (_ => { });

    public string ReceiptDirectory => Path.Combine(settings.StateDirectory, "receipts");
    public string LogDirectory => Path.Combine(settings.StateDirectory, "logs");

    public async Task<WorkContainerReceipt> RunAsync(
        WorkContainerAttempt attempt, string image, WorkContainerGrant grant, CancellationToken ct)
    {
        using var session = new WorkContainerLauncherSession(settings.Launcher);
        WorkContainerLaunchPlanner.Validate(attempt, image);
        var spool = attempt.ExportResult ? new WorkContainerResultSpool(settings.StateDirectory, WorkResultOwner.From(attempt)) : null;
        await using var exportLock = spool is null ? null : await spool.LockAsync(ct);
        try
        {
            return spool?.OwnsAttempt == true
                ? await ResumeExportAsync(attempt, image, spool, session, ct)
                : await RunCoreAsync(attempt, image, grant, session, spool, ct);
        }
        finally
        {
            // A typed attempt owns its reservation until cleanup is verified.
            // Cancellation of this observer leaves that custody for the role daemon.
            if (spool is null)
                await ReleaseReservationAsync(session, attempt.AttemptId);
        }
    }

    private async Task ReleaseReservationAsync(WorkContainerLauncherSession session, string attemptId)
    {
        try { await session.RevokeAsync(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException)
        {
            _log($"work-container launcher reservation release pending reconciliation attempt={attemptId}");
        }
    }

    internal static async Task RecoverPendingResultAsync(string runnerState, WorkResultOwner owner,
        string? inputSha, CancellationToken ct, Func<CancellationToken, Task>? confirm = null,
        Func<IWorkContainerCredentialSource>? credentialSource = null, bool abandon = false)
    {
        var state = WorkContainerResultSpool.StateDirectory(runnerState);
        if (!new WorkContainerResultSpool(state, owner).IsPending) return;
        var settings = WorkContainerSettings.FromEnvironment(Environment.GetEnvironmentVariable,
            WorkContainerSettings.HostCores(), HostMemory.Read().TotalBytes, state);
        if (!OperatingSystem.IsLinux() || settings.Launcher is not { Length: > 0 } launcher)
            throw new InvalidDataException("A pending container export requires the restricted launcher.");
        var executor = new WorkContainerExecutor(new CliWorkContainerRuntime(settings.Runtime, launcher),
            settings, credentials: credentialSource is null ? null : new RecoveryCredentialSource(credentialSource));
        while (true)
        {
            try
            {
                await executor.RecoverAsync(owner, inputSha, ct, confirm, abandon);
                return;
            }
            catch (Exception ex) when (!abandon && !ct.IsCancellationRequested &&
                (ex is IOException or HttpRequestException || RemoteRunnerDaemon.IsTransientServerFault(ex)))
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
        }
    }

    internal static async Task WatchUnadoptedAsync(string runnerState, WorkResultOwner owner,
        string? inputSha, string workerDirectory, DateTime leaseExpiresAt, TimeSpan interval, Action<string> log,
        CancellationToken ct,
        Func<IWorkContainerCredentialSource>? credentialSource = null)
    {
        if (!new WorkContainerResultSpool(WorkContainerResultSpool.StateDirectory(runnerState), owner).IsPending)
            return;
        try
        {
            var persistedExpiry = DurableLeaseAuthority.Read(workerDirectory)?.LeaseExpiresAtUtc;
            var expiry = persistedExpiry is { } expiryFromHeartbeat && expiryFromHeartbeat > leaseExpiresAt
                ? expiryFromHeartbeat : leaseExpiresAt;
            var remaining = DurableLeaseAuthority.ComputeStopBefore(expiry, interval) - DateTime.UtcNow;
            if (remaining > TimeSpan.Zero) await Task.Delay(remaining, ct);
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await RecoverPendingResultAsync(runnerState, owner, inputSha, ct,
                        credentialSource: credentialSource, abandon: true);
                    return;
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or HttpRequestException)
                {
                    log($"expired container cleanup pending attempt={owner.Attempt}: {ex.Message}");
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    internal async Task RecoverAsync(WorkResultOwner owner, string? inputSha, CancellationToken ct,
        Func<CancellationToken, Task>? confirm, bool abandon = false)
    {
        var spool = new WorkContainerResultSpool(settings.StateDirectory, owner);
        await using var held = await spool.LockAsync(ct);
        var intent = spool.ReadIntent();
        if (intent is null) return;
        if (intent.Owner != owner || intent.InputSha != inputSha)
            throw new InvalidDataException("Pending container export does not match the persisted claim.");
        var attempt = new WorkContainerAttempt(owner.Host, owner.Role, owner.Attempt, owner.Lease,
            owner.Fence, owner.Epoch, intent.RepositoryKey, intent.RepositorySource ?? "https://invalid.invalid",
            intent.InputSha, ["/bin/true"])
        {
            ExportResult = true,
            SourceLineage = intent.SourceLineage,
        };
        using var session = new WorkContainerLauncherSession(settings.Launcher);
        if (!abandon) ArgumentNullException.ThrowIfNull(confirm);
        await ResumeExportAsync(attempt, intent.Image, spool, session, ct, confirm, abandon);
    }

    private async Task<WorkContainerReceipt> ResumeExportAsync(WorkContainerAttempt attempt, string image,
        WorkContainerResultSpool spool, WorkContainerLauncherSession session, CancellationToken ct,
        Func<CancellationToken, Task>? confirm = null, bool abandon = false)
    {
        var started = _clock.GetUtcNow();
        ct.ThrowIfCancellationRequested();
        if (!abandon && confirm is not null) await confirm(ct);
        var exported = abandon ? null : spool.ReadExport();
        var missing = spool.ReadMissing();
        var pending = spool.ReadIntent();
        var input = pending ?? exported?.Input ?? missing?.Input;
        if (input is null && spool.IsAcknowledged)
            return Finish(attempt, image, "", "result-acknowledged", "Container result was already acknowledged.",
                null, null, new(null, null, null, null, Elapsed(started)), Empty, true, null, true, [], started);
        if (input is null || input.Owner != WorkResultOwner.From(attempt) || input.InputSha != attempt.ExactSha
            || input.Image != image || input.SourceLineage != attempt.SourceLineage || input.RepositoryKey != attempt.RepositoryKey)
            throw new InvalidDataException("Container export replay does not match the admitted attempt.");

        var plan = WorkContainerLaunchPlanner.Plan(attempt, image, input.Limits, settings, uid: input.Uid);
        if (input.ContainerName is not null && input.ContainerName != plan.ContainerName)
            throw new InvalidDataException("Persisted container handle does not match the admitted attempt.");

        var target = input.Owner.Authority(live: !abandon);
        var exitCode = exported?.ExitCode ?? missing?.ExitCode;
        var resultMissing = missing is not null;
        if (abandon && !spool.IsExported && !resultMissing && !spool.IsAcknowledged)
        {
            spool.RecordMissing(input, null);
            resultMissing = true;
        }
        if (!abandon && pending is not null && !pending.RuntimeRemoved)
        {
            // The launcher serializes reconciliation with create and start.
            // This scope cannot revoke reservations belonging to other attempts.
            await WorkContainerLauncherSession.ReconcileAuthorityAsync(settings.Launcher, attempt.HostId,
                [target], ct, target: target);
        }
        if (exported is null && !spool.IsExported && !resultMissing && !spool.IsAcknowledged)
        {
            var inventory = await runtime.ListManagedAsync(attempt.HostId, attempt.AttemptId, ct);
            var container = inventory.Containers.SingleOrDefault(item =>
                item.Resource.Name == plan.ContainerName && target.Matches(item.Resource));
            var canObserve = !abandon && File.Exists(spool.StartedPath)
                && (settings.Launcher is null || input.Capability is not null)
                && container?.State is "running" or "exited"
                && inventory.Volumes.Any(volume => volume.Name == plan.AttemptVolume && target.Matches(volume));
            if (canObserve)
            {
                session.Resume(input.Capability);
                exitCode = await WaitForExportAsync(attempt, plan, spool, input, container!.State == "running", ct, confirm);
                resultMissing = spool.IsMissing;
            }
            else
            {
                spool.RecordMissing(input, null);
                resultMissing = true;
            }
        }

        return await FinishExportAsync(attempt, plan, spool, pending, exitCode, resultMissing, started, ct);
    }

    private async Task<int> WaitForExportAsync(WorkContainerAttempt attempt, WorkContainerLaunchPlan plan,
        WorkContainerResultSpool spool, WorkContainerResultSpool.Intent input, bool running, CancellationToken ct,
        Func<CancellationToken, Task>? confirm = null, WorkCredential? initial = null)
    {
        using var renewalStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var renewal = Task.CompletedTask;
        if (running && credentials is not null && input.CredentialIssuanceId is { } issuance)
        {
            var current = initial ?? new WorkCredential(issuance, "", input.CredentialExpiresAt);
            renewal = RenewCredentialUntilStoppedAsync(attempt, plan.ContainerName, current, credentials,
                _ => { }, renewalStop.Token, refreshImmediately: initial is null);
        }
        int? exitCode;
        try { exitCode = await runtime.WaitAsync(plan.ContainerName, ct); }
        finally
        {
            renewalStop.Cancel();
            try { await renewal; }
            catch (OperationCanceledException) when (renewalStop.IsCancellationRequested) { }
        }
        if (exitCode is null) throw new IOException("Runtime did not provide the container result exit code.");
        if (confirm is not null) await confirm(ct);
        await TryExportAsync(plan, spool, input, exitCode.Value, ct);
        return exitCode.Value;
    }

    private async Task<WorkContainerReceipt> FinishExportAsync(WorkContainerAttempt attempt,
        WorkContainerLaunchPlan plan, WorkContainerResultSpool spool, WorkContainerResultSpool.Intent? pending,
        int? exitCode, bool resultMissing, DateTimeOffset started, CancellationToken ct,
        DateTimeOffset? grantedAt = null, double? pullMs = null)
    {
        string? logPath = null;
        LogMarkers markers = new(null, null, null, Empty, false);
        if (pending is not null)
        {
            spool.ConfirmExportDurable();
            using var daemon = new WorkContainerLauncherSession(settings.Launcher);
            if (!pending.RuntimeRemoved)
            {
                var target = pending.Owner.Authority(live: false);
                var actions = await ReconcileAsync(attempt.HostId, [target], ct, target);
                if (actions.Any(action => action.Kind == "container" && action.Name == plan.ContainerName))
                {
                    logPath = Path.Combine(LogDirectory, $"orphan-{plan.ContainerName}.log");
                    markers = ParseMarkers(await File.ReadAllTextAsync(logPath, ct), attempt.ExactSha);
                }
                pending = pending with { RuntimeRemoved = true };
                spool.Begin(pending);
            }
            if (pending.CredentialIssuanceId is { } issuance)
            {
                var source = credentials ?? throw new InvalidDataException("Container credential cleanup requires its broker.");
                var credential = new WorkCredential(issuance, "", pending.CredentialExpiresAt);
                if (pending.CredentialRevocation is null)
                {
                    var revoked = await source.RevokeAsync(attempt, credential, ct);
                    pending = pending with { CredentialRevocation = revoked };
                    spool.Begin(pending);
                }
                if (!pending.CredentialDeletionRecorded)
                {
                    await source.RecordDeletionAsync(attempt, credential, "container-tmpfs-removed", ct);
                    spool.Begin(pending with { CredentialDeletionRecorded = true });
                }
            }
        }
        var outcome = spool.IsAcknowledged ? "result-acknowledged" : resultMissing ? "runtime-lost"
            : exitCode == 0 ? "succeeded" : "failed";
        var reason = resultMissing ? WorkContainerResultSpool.MissingResultReason : "Durable container result.";
        var receipt = Finish(attempt, plan.Image, plan.ContainerName, outcome, reason, exitCode,
            plan.Limits, MeasureTimings(markers, started, grantedAt, pullMs), markers.Cache, !resultMissing || markers.ShaVerified,
            logPath, true, [], started, pending?.CredentialRevocation,
            pending?.CredentialIssuanceId is null ? null : "container-tmpfs-removed", pending?.CredentialIssuanceId,
            allocatedBytes: markers.AllocatedBytes, rejectedMirrorGeneration: markers.RejectedMirrorGeneration);
        if (pending is not null) spool.FinishCleanup();
        return receipt;
    }

    private sealed class RecoveryCredentialSource(Func<IWorkContainerCredentialSource> create) : IWorkContainerCredentialSource
    {
        private readonly Lazy<IWorkContainerCredentialSource> _source = new(create);
        public Task<WorkCredential> AcquireAsync(WorkContainerAttempt attempt, CancellationToken ct) =>
            _source.Value.AcquireAsync(attempt, ct);
        public Task<WorkCredential?> RenewAsync(WorkContainerAttempt attempt, WorkCredential current, CancellationToken ct) =>
            _source.Value.RenewAsync(attempt, current, ct);
        public Task<string> RevokeAsync(WorkContainerAttempt attempt, WorkCredential current, CancellationToken ct) =>
            _source.Value.RevokeAsync(attempt, current, ct);
        public Task RecordDeletionAsync(WorkContainerAttempt attempt, WorkCredential current, string status, CancellationToken ct) =>
            _source.Value.RecordDeletionAsync(attempt, current, status, ct);
    }

    private async Task<bool> TryExportAsync(WorkContainerLaunchPlan plan,
        WorkContainerResultSpool spool, WorkContainerResultSpool.Intent input, int exitCode, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var exported = await runtime.ExportResultAsync(plan.ContainerName, deadline.Token);
        ct.ThrowIfCancellationRequested();
        if (exported.ResultMissing)
        {
            spool.RecordMissing(input, exitCode);
            return false;
        }
        if (!exported.Ok) throw new InvalidDataException($"Typed result export unavailable for attempt {input.Owner.Attempt}.");
        spool.Store(input, exitCode, exported.Output);
        return true;
    }

    private async Task<WorkContainerReceipt> RunCoreAsync(
        WorkContainerAttempt attempt, string image, WorkContainerGrant grant,
        WorkContainerLauncherSession session, WorkContainerResultSpool? spool, CancellationToken ct)
    {
        var started = _clock.GetUtcNow();
        WorkContainerLaunchPlanner.Validate(attempt, image);

        // 1. Cheap pre-admission: an over-budget or stale grant never touches the runtime.
        var precheck = WorkContainerAdmissionPolicy.Decide(grant, Budget(0), settings);
        if (!precheck.Admitted) return Denied(attempt, image, precheck.Reason, started);

        double? pullMs = null;
        async Task<WorkContainerReceipt?> EnsureImageAsync()
        {
            if (await runtime.ImagePresentAsync(image, ct)) return null;
            var pullStart = _clock.GetTimestamp();
            var pulled = await runtime.PullAsync(image, ct);
            pullMs = _clock.GetElapsedTime(pullStart).TotalMilliseconds;
            return pulled.Ok ? null : Finish(attempt, image, "", "image-unavailable", pulled.Output, null, null,
                new(pullMs, null, null, null, Elapsed(started)), Empty, false, null, true, [], started);
        }

        // The direct runtime keeps the original preflight. A socket pull
        // needs the privileged reservation before any image download.
        if (settings.Launcher is null && await EnsureImageAsync() is { } missingImage) return missingImage;

        WorkContainerLaunchPlan plan;
        WorkContainerResultSpool.Intent? exportInput = null;
        DateTimeOffset grantedAt;
        WorkContainerReceipt? launchFailure = null;
        Directory.CreateDirectory(settings.StateDirectory);
        await using (var _ = await HostFileOperationLock.AcquireAsync(Path.Combine(settings.StateDirectory, "grants.lock"), ct))
        {
            var inventory = await runtime.ListManagedAsync(attempt.HostId, null, ct);
            if (inventory.Containers.Any(item => item.Resource.AttemptId == attempt.AttemptId && item.HoldsGrant))
                return Denied(attempt, image, "attempt-already-running: one container per attempt.", started);
            var admission = WorkContainerAdmissionPolicy.Decide(grant, Budget(inventory.ReservedHalfCores), settings);
            if (!admission.Admitted) return Denied(attempt, image, admission.Reason, started);
            var uidsInUse = inventory.Containers.Where(item => item.HoldsGrant && item.Uid > 0)
                .Select(item => item.Uid).ToHashSet();
            plan = WorkContainerLaunchPlanner.Plan(attempt, image, admission.Limits!, settings,
                credentialRequired: credentials is not null,
                uid: WorkContainerIdentity.Allocate(attempt.AttemptId, attempt.Fence, uidsInUse));
            if (spool is not null)
            {
                exportInput = new(WorkResultOwner.From(attempt), attempt.ExactSha, image,
                    attempt.SourceLineage, attempt.RepositoryKey, plan.Uid, plan.Limits, null, plan.ContainerName,
                    credentials is null ? null : attempt.RepositorySource);
                spool.Begin(exportInput);
            }
            try { await session.AuthorizeAsync(attempt, plan, settings.CacheVersion, grant, ct); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return Denied(attempt, image, "launcher-attempt-capability-unavailable: " + ex.Message, started);
            }
            if (spool is not null)
            {
                exportInput = exportInput! with { Capability = session.Token };
                spool.Begin(exportInput);
            }
            grantedAt = _clock.GetUtcNow();
            if (settings.Launcher is null) launchFailure = await MaterializeAsync(plan);
        }
        if (settings.Launcher is not null)
        {
            if (await EnsureImageAsync() is { } missingReservedImage)
            {
                if (spool is not null)
                {
                    spool.RecordMissing(exportInput!, null);
                    await FinishExportAsync(attempt, plan, spool, exportInput, null, true, started, ct);
                }
                return missingReservedImage;
            }
            grantedAt = _clock.GetUtcNow();
            launchFailure = await MaterializeAsync(plan);
        }
        if (launchFailure is not null) return launchFailure;
        if (spool is not null)
            return await RunExportingAsync(attempt, plan, grant, spool, exportInput!, started, grantedAt, pullMs, ct);

        async Task<WorkContainerReceipt?> MaterializeAsync(WorkContainerLaunchPlan launch)
        {
            WorkRuntimeResult outcome;
            try
            {
                var volume = await runtime.CreateVolumeAsync(launch.AttemptVolume, launch.Labels, ct);
                var prepared = volume.Ok ? await runtime.PrepareAsync(launch.PrepareArguments, ct) : volume;
                outcome = prepared.Ok ? await runtime.CreateContainerAsync(launch.CreateArguments, ct) : prepared;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (spool is not null) throw;
                var remaining = await CleanupAsync(launch, attempt, CancellationToken.None);
                return Finish(attempt, image, launch.ContainerName, "stopped", "lease lost or host stopping.", null, launch.Limits,
                    new(pullMs, null, null, null, Elapsed(started)), Empty, false, null, remaining.Count == 0, remaining, started);
            }
            if (outcome.Ok) return null;
            if (spool is not null)
            {
                spool.RecordMissing(exportInput!, null);
                return await FinishExportAsync(attempt, launch, spool, exportInput, null, true, started, ct);
            }
            var residue = await CleanupAsync(launch, attempt, CancellationToken.None);
            return Finish(attempt, image, launch.ContainerName, "launch-failed", outcome.Output, null, launch.Limits,
                new(pullMs, null, null, null, Elapsed(started)), Empty, false, null, residue.Count == 0, residue, started);
        }

        // 4. Run. Cancellation means lease loss or host stop: the container is
        //    removed, never left to finish unfenced.
        int? exitCode = null;
        (string Outcome, string Reason)? failure = null;
        WorkCredential? credential = null;
        var refreshCount = 0;
        string? revocationStatus = null;
        string? logPath = null;
        LogMarkers markers = new(null, null, null, Empty, false);
        IReadOnlyList<string> cleanupResidue = [];
        string? deletionStatus = null;
        using var renewalStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task renewalTask = Task.CompletedTask;
        try
        {
            if (credentials is not null)
                credential = await credentials.AcquireAsync(attempt, ct);
            var start = await runtime.StartAsync(plan.ContainerName, ct);
            if (start.Ok && reportStarted is not null)
            {
                try { await reportStarted(attempt, image, grant.HalfCores, ct); }
                catch (Exception) { _log($"work-container visibility receipt pending attempt={attempt.AttemptId}"); }
            }
            if (!start.Ok)
            {
                failure = ("launch-failed", start.Output);
            }
            else
            {
                if (credential is not null && credentials is not null)
                {
                    var injected = await runtime.InjectGitTokenAsync(plan.ContainerName, credential.Token, ct);
                    if (!injected.Ok) throw new InvalidOperationException(injected.Output);
                    renewalTask = RenewCredentialUntilStoppedAsync(attempt, plan.ContainerName,
                        credential, credentials, renewed =>
                        {
                            credential = renewed;
                            refreshCount++;
                        }, renewalStop.Token);
                }
                exitCode = await runtime.WaitAsync(plan.ContainerName, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            failure = ("stopped", "lease lost or host stopping; container removed.");
        }
        catch (Exception ex) when (credentials is not null
            && ex is InvalidOperationException or HttpRequestException or IOException or JsonException)
        {
            failure = ("credential-unavailable", "Attempt credential exchange or injection failed.");
        }
        finally
        {
            renewalStop.Cancel();
            try { await renewalTask; }
            catch (OperationCanceledException) { _log($"work-container credential renewal stopped attempt={attempt.AttemptId}"); }
            if (credential is not null && credentials is not null)
            {
                try { revocationStatus = await credentials.RevokeAsync(attempt, credential, CancellationToken.None); }
                catch (Exception) { revocationStatus = "expiry-backstop"; }
            }
            try
            {
                (logPath, markers) = await FlushLogAsync(plan, attempt, credentials is not null, CancellationToken.None);
            }
            finally
            {
                cleanupResidue = await CleanupAsync(plan, attempt, CancellationToken.None);
                deletionStatus = cleanupResidue.Count == 0 ? "container-tmpfs-removed" : "cleanup-residue";
                if (credential is not null && credentials is not null && cleanupResidue.Count == 0)
                {
                    try { await credentials.RecordDeletionAsync(attempt, credential, deletionStatus, CancellationToken.None); }
                    catch (Exception) { deletionStatus = "server-receipt-pending"; }
                }
            }
        }

        // The verification command can return the same numeric codes as the entry script.
        var (outcome, reason) = failure ?? (exitCode switch
        {
            0 => ("succeeded", "work command exited 0."),
            WorkContainerLaunchPlanner.ShaMismatchExitCode when markers.FirstCommand is null =>
                ("sha-mismatch", "The exact SHA or required source lineage could not be verified before the work command."),
            WorkContainerLaunchPlanner.PreparationFailedExitCode
                when attempt.PrepareProject && markers.PrepareFinished is not null && markers.FirstCommand is null =>
                ("preparation-failed", "Project preparation failed before verification."),
            WorkContainerLaunchPlanner.PreparationFailedExitCode when attempt.PrepareProject && markers.FirstCommand is null =>
                ("failed", "Container exited 88 without evidence that preparation finished."),
            null => ("runtime-lost", "the runtime did not report an exit code."),
            var code => ("failed", $"work command exited {code}."),
        });
        return Finish(attempt, image, plan.ContainerName, outcome, reason, exitCode, plan.Limits,
            MeasureTimings(markers, started, grantedAt, pullMs), markers.Cache, markers.ShaVerified,
            logPath, cleanupResidue.Count == 0, cleanupResidue, started, revocationStatus, deletionStatus,
            credential?.IssuanceId, refreshCount, markers.AllocatedBytes, markers.RejectedMirrorGeneration);
    }

    private WorkContainerTimings MeasureTimings(LogMarkers markers, DateTimeOffset started,
        DateTimeOffset? grantedAt, double? pullMs)
    {
        var firstCommand = markers.FirstCommand is { } first && grantedAt is { } granted
            ? (first - granted).TotalMilliseconds : (double?)null;
        var materializeEnd = markers.Prepare ?? markers.FirstCommand;
        var materialize = markers.Materialize is { } m && materializeEnd is { } f ? (f - m).TotalMilliseconds : (double?)null;
        var preparation = markers is { Prepare: { } p, PrepareFinished: { } pf } ? (pf - p).TotalMilliseconds : (double?)null;
        var command = markers is { FirstCommand: { } c, Exit: { } e } ? (e - c).TotalMilliseconds : (double?)null;
        return new(pullMs, firstCommand, materialize, command, Elapsed(started), preparation);
    }

    private async Task<WorkContainerReceipt> RunExportingAsync(WorkContainerAttempt attempt,
        WorkContainerLaunchPlan plan, WorkContainerGrant grant, WorkContainerResultSpool spool,
        WorkContainerResultSpool.Intent input, DateTimeOffset started, DateTimeOffset grantedAt,
        double? pullMs, CancellationToken ct)
    {
        WorkCredential? credential = null;
        if (credentials is not null)
        {
            credential = await credentials.AcquireAsync(attempt, issued =>
            {
                input = input with { CredentialIssuanceId = issued.IssuanceId, CredentialExpiresAt = issued.ExpiresAtUtc };
                spool.Begin(input);
            }, ct);
        }
        spool.RecordStart();
        var start = await runtime.StartAsync(plan.ContainerName, ct);
        if (!start.Ok)
        {
            // An error reply can follow an accepted start. Resolve the actual
            // runtime state through the same restart path before giving up custody.
            throw new IOException("Container start outcome requires reconciliation.");
        }
        if (reportStarted is not null)
        {
            try { await reportStarted(attempt, plan.Image, grant.HalfCores, ct); }
            catch (Exception) { _log($"work-container visibility receipt pending attempt={attempt.AttemptId}"); }
        }
        if (credential is not null)
        {
            var injected = await runtime.InjectGitTokenAsync(plan.ContainerName, credential.Token, ct);
            if (!injected.Ok) throw new IOException("Container credential injection requires reconciliation.");
        }
        var exitCode = await WaitForExportAsync(attempt, plan, spool, input, running: true, ct, initial: credential);
        return await FinishExportAsync(attempt, plan, spool, input, exitCode, spool.IsMissing, started, ct, grantedAt, pullMs);
    }

    private async Task RenewCredentialUntilStoppedAsync(WorkContainerAttempt attempt, string container,
        WorkCredential initial, IWorkContainerCredentialSource source, Action<WorkCredential> onRenewed,
        CancellationToken ct, bool refreshImmediately = false)
    {
        var current = initial;
        WorkCredential? pending = null;
        while (!ct.IsCancellationRequested)
        {
            if (!refreshImmediately) await Task.Delay(TimeSpan.FromSeconds(30), _clock, ct);
            refreshImmediately = false;
            if (pending is null && current.Token.Length > 0 && current.ExpiresAtUtc > _clock.GetUtcNow().UtcDateTime.AddMinutes(5)) continue;
            try
            {
                pending ??= await source.RenewAsync(attempt, current, ct);
                if (pending is null) continue;
                var injected = await runtime.InjectGitTokenAsync(container, pending.Token, ct);
                if (!injected.Ok) throw new InvalidOperationException(injected.Output);
                current = pending;
                pending = null;
                onRenewed(current);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception) { _log($"work-container credential renewal unavailable attempt={attempt.AttemptId}"); }
        }
    }

    /// <summary>
    /// Restart reconciliation against the host's persisted attempt authority.
    /// Logs are flushed before any removal; nothing is ever started.
    /// </summary>
    public async Task<IReadOnlyList<WorkReconciliationAction>> ReconcileAsync(
        string hostId, IReadOnlyList<WorkAttemptAuthority> authority, CancellationToken ct)
        => await ReconcileAsync(hostId, authority, ct, target: null);

    private async Task<IReadOnlyList<WorkReconciliationAction>> ReconcileAsync(
        string hostId, IReadOnlyList<WorkAttemptAuthority> authority, CancellationToken ct, WorkAttemptAuthority? target)
    {
        await WorkContainerLauncherSession.ReconcileAuthorityAsync(settings.Launcher, hostId, authority, ct, target: target);
        var byAttempt = authority.GroupBy(item => item.AttemptId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(item => item.Fence).First(), StringComparer.Ordinal);
        var inventory = await runtime.ListManagedAsync(hostId, target?.AttemptId, ct);
        var actions = new List<WorkReconciliationAction>();
        var keptVolumes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var container in inventory.Containers)
        {
            var resource = container.Resource;
            if (target is not null && !target.Matches(resource)) continue;
            var live = byAttempt.GetValueOrDefault(resource.AttemptId);
            var verdict = WorkContainerReconciliationPolicy.Decide(resource, live);
            if (container.State == "exited" && live is { Live: true, AuthorityEpoch: > 0 }
                && live.LeaseId == resource.LeaseId && live.Fence == resource.Fence
                && live.AuthorityEpoch == resource.AuthorityEpoch
                && new[] { "coding", "review" }.Any(role =>
                    new WorkContainerResultSpool(settings.StateDirectory,
                        new(hostId, role, resource.AttemptId, resource.LeaseId, resource.Fence, resource.AuthorityEpoch)).IsPending))
                verdict = new(WorkResourceAction.Keep, "live-fence-result-export-pending.");
            if (verdict.Action == WorkResourceAction.FlushAndRemove)
            {
                var logs = await runtime.LogsAsync(resource.Name, ct);
                if (target is not null && !logs.Ok)
                    throw new IOException($"Could not flush the log for container {resource.Name}.");
                WriteDurably(Path.Combine(LogDirectory, $"orphan-{resource.Name}.log"), SafeMarkerLog(logs.Output));
                var removed = await runtime.RemoveContainerAsync(resource.Name, ct);
                if (!removed.Ok) throw new InvalidOperationException($"Could not remove orphan container {resource.Name}: {removed.Output}");
            }
            else keptVolumes.Add(resource.Name);
            actions.Add(new("container", resource.Name, resource.AttemptId, resource.Fence, verdict.Action.ToString(), verdict.Reason));
            _log($"work-container reconcile container={resource.Name} attempt={resource.AttemptId} fence={resource.Fence} action={verdict.Action} reason={verdict.Reason}");
        }
        foreach (var volume in inventory.Volumes)
        {
            if (target is not null && !target.Matches(volume)) continue;
            var verdict = keptVolumes.Contains(volume.Name)
                ? new WorkResourceVerdict(WorkResourceAction.Keep, "volume-of-kept-container.")
                : WorkContainerReconciliationPolicy.Decide(volume, byAttempt.GetValueOrDefault(volume.AttemptId));
            // A live attempt keeps its volume only while its container runs.
            if (verdict.Action == WorkResourceAction.Keep && !keptVolumes.Contains(volume.Name))
                verdict = new(WorkResourceAction.FlushAndRemove, "volume-without-running-container.");
            if (verdict.Action == WorkResourceAction.FlushAndRemove)
            {
                var removed = await runtime.RemoveVolumeAsync(volume.Name, ct);
                if (!removed.Ok) throw new InvalidOperationException($"Could not remove orphan volume {volume.Name}: {removed.Output}");
            }
            actions.Add(new("volume", volume.Name, volume.AttemptId, volume.Fence, verdict.Action.ToString(), verdict.Reason));
            _log($"work-container reconcile volume={volume.Name} attempt={volume.AttemptId} fence={volume.Fence} action={verdict.Action} reason={verdict.Reason}");
        }
        if (target is not null && !target.Live)
        {
            var remaining = await runtime.ListManagedAsync(hostId, target.AttemptId, ct);
            if (remaining.Containers.Any(item => target.Matches(item.Resource)) || remaining.Volumes.Any(target.Matches))
                throw new IOException("Container reconciliation left resources for the persisted attempt.");
        }
        await WorkContainerLauncherSession.ReconcileAuthorityAsync(settings.Launcher, hostId, authority, ct, sweep: true, target: target);
        if (target is null)
            WriteDurably(Path.Combine(settings.StateDirectory, "reconcile-latest.json"), JsonSerializer.Serialize(actions, Json));
        return actions;
    }

    private WorkContainerHostBudget Budget(int reserved)
    {
        var memory = _readMemory();
        return new WorkContainerHostBudget(reserved, memory.AvailableBytes, memory.TotalBytes);
    }

    private async Task<IReadOnlyList<string>> CleanupAsync(WorkContainerLaunchPlan plan, WorkContainerAttempt attempt, CancellationToken ct)
    {
        IReadOnlyList<string> residue = [];
        for (var round = 0; round < 3; round++)
        {
            await runtime.RemoveContainerAsync(plan.PrepareContainerName, ct);
            await runtime.RemoveContainerAsync(plan.ContainerName, ct);
            await runtime.RemoveVolumeAsync(plan.AttemptVolume, ct);
            var inventory = await runtime.ListManagedAsync(attempt.HostId, attempt.AttemptId, ct);
            residue = inventory.Containers.Where(item => item.Resource.Fence == attempt.Fence).Select(item => $"container:{item.Resource.Name}")
                .Concat(inventory.Volumes.Where(item => item.Fence == attempt.Fence).Select(item => $"volume:{item.Name}"))
                .ToArray();
            if (residue.Count == 0) break;
            await Task.Delay(TimeSpan.FromMilliseconds(250 * (round + 1)), ct);
        }
        return residue;
    }

    internal sealed record LogMarkers(
        DateTimeOffset? Materialize,
        DateTimeOffset? FirstCommand,
        DateTimeOffset? Exit,
        IReadOnlyDictionary<string, string> Cache,
        bool ShaVerified,
        DateTimeOffset? Prepare = null,
        DateTimeOffset? PrepareFinished = null,
        IReadOnlyDictionary<string, long>? AllocatedBytes = null,
        string? RejectedMirrorGeneration = null);

    private async Task<(string? Path, LogMarkers Markers)> FlushLogAsync(
        WorkContainerLaunchPlan plan, WorkContainerAttempt attempt, bool safeMarkersOnly, CancellationToken ct)
    {
        var logs = await runtime.LogsAsync(plan.ContainerName, ct);
        var path = Path.Combine(LogDirectory, $"{plan.ContainerName}.log");
        var markers = ParseMarkers(logs.Output, attempt.ExactSha);
        WriteDurably(path, safeMarkersOnly ? SafeMarkerLog(markers) : logs.Output);
        return (path, markers);
    }

    private static string SafeMarkerLog(string raw) => SafeMarkerLog(ParseMarkers(raw));

    private static string SafeMarkerLog(LogMarkers markers)
        => JsonSerializer.Serialize(new
        {
            markers.Materialize,
            markers.FirstCommand,
            markers.Exit,
            markers.Cache,
            markers.ShaVerified,
            markers.Prepare,
            markers.PrepareFinished,
            markers.AllocatedBytes,
            markers.RejectedMirrorGeneration,
            Output = "omitted-credential-boundary",
        }, Json);

    /// <summary>Reads phase, cache and SHA markers from a timestamped runtime log.</summary>
    internal static LogMarkers ParseMarkers(string log, string? exactSha = null)
    {
        DateTimeOffset? materialize = null, firstCommand = null, exit = null, prepare = null, prepareFinished = null;
        var allocated = new Dictionary<string, long>(StringComparer.Ordinal);
        string? rejectedMirrorGeneration = null;
        var cache = new Dictionary<string, string>(StringComparer.Ordinal);
        var verified = false;
        foreach (var raw in log.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var space = line.IndexOf(' ');
            if (space <= 0) continue;
            var stamp = ParseTimestamp(line[..space]);
            var text = line[(space + 1)..];
            if (text == "AGENT_PHASE materialize") materialize ??= stamp;
            else if (text == "AGENT_PHASE prepare") prepare ??= stamp;
            else if (text == "AGENT_PHASE prepare-finished") prepareFinished ??= stamp;
            else if (firstCommand is null && text.StartsWith("AGENT_MIRROR_REJECTED ", StringComparison.Ordinal))
            {
                var generation = text["AGENT_MIRROR_REJECTED ".Length..];
                if (generation.EndsWith(".git", StringComparison.Ordinal) && generation.Length <= 128
                    && generation.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_'))
                    rejectedMirrorGeneration ??= generation;
            }
            else if (text == "AGENT_PHASE first-command") firstCommand ??= stamp;
            else if (text.StartsWith("AGENT_PHASE exit ", StringComparison.Ordinal)) exit ??= stamp;
            else if (firstCommand is null && text.StartsWith("AGENT_ALLOCATED_BYTES ", StringComparison.Ordinal))
            {
                var parts = text.Split(' ');
                if (parts.Length == 3 && (parts[1] is "checkout" or "prepared" or "dependency-cache")
                    && long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var bytes))
                    allocated.TryAdd(parts[1], bytes);
            }
            else if (firstCommand is null && text.StartsWith("AGENT_CACHE ", StringComparison.Ordinal))
            {
                var parts = text.Split(' ');
                if (parts.Length == 3 && WorkContainerLaunchPlanner.SeedNames.Contains(parts[1])
                    && (parts[2] is "hit" or "miss" or "refresh" or "quarantined" or "cow-unavailable"))
                    cache[parts[1]] = parts[2];
            }
            else if (firstCommand is null && text.StartsWith("AGENT_SHA_MISMATCH ", StringComparison.Ordinal)) verified = false;
            else if (firstCommand is null && text.StartsWith("AGENT_SHA_VERIFIED ", StringComparison.Ordinal)
                && (exactSha is null || text == "AGENT_SHA_VERIFIED " + exactSha))
                verified = true;
        }
        return new(materialize, firstCommand, exit, cache, verified, prepare, prepareFinished, allocated, rejectedMirrorGeneration);
    }

    private static DateTimeOffset? ParseTimestamp(string value)
    {
        // Runtimes print nanoseconds; .NET parses at most seven fraction digits.
        var dot = value.IndexOf('.');
        if (dot > 0)
        {
            var end = dot + 1;
            while (end < value.Length && char.IsDigit(value[end])) end++;
            var fraction = value[(dot + 1)..end];
            if (fraction.Length > 7) value = value[..(dot + 1)] + fraction[..7] + value[end..];
        }
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed : null;
    }

    private static readonly IReadOnlyDictionary<string, string> Empty = new Dictionary<string, string>();

    private WorkContainerReceipt Denied(WorkContainerAttempt attempt, string image, string reason, DateTimeOffset started)
    {
        _log($"work-container denied attempt={attempt.AttemptId} fence={attempt.Fence} reason={reason}");
        return Finish(attempt, image, "", "denied", reason, null, null, new(null, null, null, null, Elapsed(started)),
            Empty, false, null, true, [], started);
    }

    private double Elapsed(DateTimeOffset started) => (_clock.GetUtcNow() - started).TotalMilliseconds;

    private WorkContainerReceipt Finish(
        WorkContainerAttempt attempt, string image, string container, string outcome, string reason, int? exitCode,
        WorkContainerLimits? limits, WorkContainerTimings timings, IReadOnlyDictionary<string, string> cache,
        bool shaVerified, string? logPath, bool cleanupVerified, IReadOnlyList<string> residue, DateTimeOffset started,
        string? revocationStatus = null, string? secretDeletionStatus = null,
        string? credentialIssuanceId = null, int credentialRefreshCount = 0,
        IReadOnlyDictionary<string, long>? allocatedBytes = null, string? rejectedMirrorGeneration = null)
    {
        var receipt = new WorkContainerReceipt(attempt.HostId, attempt.Role, attempt.AttemptId, attempt.LeaseId, attempt.Fence,
            image, container, outcome, reason, exitCode, limits, timings, cache, shaVerified, logPath, cleanupVerified, residue,
            started.UtcDateTime, _clock.GetUtcNow().UtcDateTime, revocationStatus, secretDeletionStatus,
            credentialIssuanceId, credentialRefreshCount, attempt.ExactSha, attempt.SourceLineage, allocatedBytes, rejectedMirrorGeneration, settings.CacheVersion);
        WriteDurably(ReceiptPath(attempt), JsonSerializer.Serialize(receipt, Json));
        _log($"work-container attempt={attempt.AttemptId} fence={attempt.Fence} outcome={outcome} cleanupVerified={cleanupVerified}");
        return receipt;
    }

    private string ReceiptPath(WorkContainerAttempt attempt) => Path.Combine(ReceiptDirectory,
        $"{WorkContainerLaunchPlanner.Sanitize(attempt.AttemptId)}-f{attempt.Fence.ToString(CultureInfo.InvariantCulture)}.json");

    /// <summary>The durable receipt of a finished or stopped attempt, or null before it exists.</summary>
    public WorkContainerReceipt? ReadReceipt(WorkContainerAttempt attempt)
        => File.Exists(ReceiptPath(attempt))
            ? JsonSerializer.Deserialize<WorkContainerReceipt>(File.ReadAllText(ReceiptPath(attempt)), Json)
            : null;

    private static void WriteDurably(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + $".{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            stream.Write(Encoding.UTF8.GetBytes(content));
            stream.Flush(true);
        }
        File.Move(temporary, path, true);
    }
}
