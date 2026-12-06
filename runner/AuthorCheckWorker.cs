using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

internal sealed class AuthorCheckWorker(
    TaskServerClient client, PostWorkHostOptions options, string? baseRepository, TimeProvider? clock = null)
{
    private static readonly PostWorkStep Build = new("author-check-build", "dotnet", [], 1200);
    // JSON stores the bounded log as Base64. Leave room for the settlement metadata.
    private const int SettlementReservationBytes = AuthorCheckProtocol.LogLimit * 2;

    public static bool Configured
        => OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RUNNER_AUTHOR_CHECK_BASE"));

    public async Task<PostWorkClaimRequest> AdvertiseAsync(PostWorkClaimRequest request, string stateDir, CancellationToken ct)
    {
        if (baseRepository is null || options.Image is null || options.Executor != PostWorkExecutorKinds.Container)
            return request;
        long freeBytes;
        try
        {
            var staging = Directory.CreateDirectory(Path.Combine(stateDir, "post-work"));
            freeBytes = new DriveInfo(staging.FullName).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return request;
        }
        var image = await PostWorkProcess.RunAsync(options.ContainerRuntime, ["image", "inspect", "--format", "{{.Id}}", options.Image!],
            stateDir, TimeSpan.FromSeconds(5), ct);
        return image.ExitCode == 0 && Directory.Exists(baseRepository)
            ? request with
            {
                AcceptAuthorCheck = true, AuthorCheckImage = options.Image, AuthorCheckDiskFreeBytes = freeBytes,
                AcceptAuthorCheckPlans = true, AcceptAuthorCheckTypedPlans = true,
            }
            : request;
    }

    public async Task RunAsync(AuthorCheckWork work, string grant, PostWorkLease lease, string directory, CancellationToken shutdown)
    {
        var authority = Authority(lease);
        using var lost = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        var watch = Stopwatch.StartNew();
        var localClock = clock ?? TimeProvider.System;
        var executionDeadline = work.ExecutionDeadlineUtc ?? lease.AcquiredAt.AddSeconds(work.Plan?.TimeoutSeconds ?? work.Profile.TimeoutSeconds);
        var safetyMargin = TimeSpan.FromSeconds(3);
        var confirmedExpiry = DateTime.MinValue;
        var renewalLock = new object();
        SetLocalDeadline(lease.ExpiresAt);
        using var execution = CancellationTokenSource.CreateLinkedTokenSource(lost.Token);
        var budget = executionDeadline - localClock.GetUtcNow().UtcDateTime;
        if (budget <= TimeSpan.Zero) execution.Cancel();
        else execution.CancelAfter(budget);
        using var stopRenewal = CancellationTokenSource.CreateLinkedTokenSource(lost.Token);
        var renew = RenewAsync();
        var output = new AuthorCheckOutput();
        var steps = new List<AuthorCheckStepResult>();
        string status;
        int? exit = null;
        long? downloadMs = null, materializationMs = null, workloadCpuMicroseconds = null;
        FileStream? recovery = null;
        try
        {
            try
            {
                Directory.CreateDirectory(directory);
                if (baseRepository is null || work.Profile.Image != options.Image || work.Profile.HalfCores != lease.GrantHalfCores)
                    throw new InvalidDataException("The host's author-check image or grant differs from the approved profile.");
                if (work.Plan is not null || work.Profile.PlanRevision is not null)
                {
                    if (work.Plan is not { } plan || work.Profile.PlanRevision is not { } revision
                        || work.PlanDigest != AuthorCheckProtocol.PlanDigest(revision, plan.Name)
                        || plan.ProfileDigest != AuthorCheckProtocol.ProfileDigest(work.Profile)
                        || plan.TimeoutSeconds < 1
                        || plan.TimeoutSeconds > Math.Min(work.Profile.TimeoutSeconds, AuthorCheckProtocol.DefaultExecutionSeconds)
                        || plan.Steps.Count is < 1 or > AuthorCheckProtocol.MaxPlanSteps
                        || AuthorCheckProtocol.SelectionError(plan.Name, plan.TestClass, plan.TimeoutSeconds) is not null)
                        throw new InvalidDataException("The named check does not match its approved plan or profile.");
                }
                if (work.Snapshot.Base != work.Profile.Base || string.IsNullOrWhiteSpace(work.Profile.RepositoryId))
                    throw new InvalidDataException("The source prerequisite does not match the approved repository profile.");
                execution.Token.ThrowIfCancellationRequested();
                var bundle = Path.Combine(directory, "source.bundle");
                var stage = Stopwatch.StartNew();
                await client.DownloadAuthorCheckSourceAsync(lease.AttemptId, new(authority, grant), work.Snapshot.Bytes, bundle, execution.Token);
                downloadMs = stage.ElapsedMilliseconds;
                stage.Restart();
                await AuthorCheckGit.VerifyAndMaterializeAsync(baseRepository, directory, work.Snapshot, execution.Token);
                materializationMs = stage.ElapsedMilliseconds;
                // Reserve an independent checkpoint before starting a build we must be able to report.
                recovery = new FileStream(SettlementPath(directory) + ".reserve", SettlementOptions(
                    FileMode.CreateNew, SettlementReservationBytes));
                recovery.Flush(flushToDisk: true);
                // Refresh authority after import, immediately before a command can start.
                var renewed = await client.RenewPostWorkAsync(lease.AttemptId, new(authority, AuthorCheckProtocol.LeaseSeconds), execution.Token);
                ConfirmRenewal(renewed);
                (exit, workloadCpuMicroseconds) = await ExecuteAsync(work, lease, directory, executionDeadline, output, steps, execution.Token);
                status = exit switch
                {
                    0 => "passed",
                    _ when steps.LastOrDefault()?.ExitCode == exit => "failed",
                    124 => "timed-out",
                    _ when work.Plan is not null => "unavailable",
                    137 => "timed-out",
                    125 or 126 or 127 => "unavailable",
                    _ => "failed",
                };
                if (work.Plan is { } completedPlan && exit == 0
                    && !AuthorCheckPlanEvidence.IsConsistent(completedPlan, status, exit, steps))
                    throw new InvalidDataException("The named check finished without complete step evidence.");
            }
            catch (PhysicalLaunchException exception)
            {
                client.HoldPhysicalLaunch(exception.Grant.AllocationVersion, exception.Message);
                output.Add("The container runtime refused the bounded author-check launch."u8);
                status = "unavailable";
            }
            catch (OperationCanceledException) when (lost.IsCancellationRequested)
            {
                await RecoverAsync(lease, directory, CancellationToken.None);
                return;
            }
            catch (OperationCanceledException) when (execution.IsCancellationRequested)
            {
                status = "timed-out";
                exit = 124;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException
                or TaskServerException or HttpRequestException or OperationCanceledException or System.ComponentModel.Win32Exception)
            {
                output.Add(Encoding.UTF8.GetBytes(ex is InvalidDataException ? ex.Message + "\n" : "Author-check infrastructure failed.\n"));
                status = "unavailable";
            }

            if (status == "timed-out")
                output.Add("Execution deadline reached. The retained log may be partial.\n"u8);
            var (log, omitted, redacted) = output.Complete();
            var report = new AuthorCheckSettlement(authority, status, exit, watch.ElapsedMilliseconds, log, omitted, redacted,
                work.Plan is null ? null : steps,
                WorkerTiming: new(downloadMs, materializationMs, workloadCpuMicroseconds),
                ExecutionBinary: work.RecordExecutionBinary ? RunnerReleaseIdentity.CurrentBinary : null);
            var saved = await TrySaveSettlementAsync(directory, report, recovery);
            while (!await CleanupAsync(lease, directory, CancellationToken.None))
                await Task.Delay(TimeSpan.FromSeconds(1), lost.Token);

            while (true)
            {
                // Cleanup can free space on the checkpoint volume. Keep the report in
                // memory and send it even if the volume still cannot accept a write.
                if (!saved)
                    saved = await TrySaveSettlementAsync(directory, report, recovery);
                try
                {
                    await FinishAsync(lease, directory, report, lost.Token);
                    return;
                }
                catch (Exception ex) when (IsTransient(ex, lost.Token))
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), lost.Token);
                }
            }
        }
        finally
        {
            recovery?.Dispose();
            await stopRenewal.CancelAsync();
            try { await renew; }
            catch (OperationCanceledException) when (stopRenewal.IsCancellationRequested) { }
        }

        void ConfirmRenewal(PostWorkLease renewed)
        {
            if (renewed.AttemptId != lease.AttemptId || Authority(renewed) != authority)
                throw new InvalidDataException("The renewed author-check lease belongs to another claim.");
            SetLocalDeadline(renewed.ExpiresAt);
        }

        void SetLocalDeadline(DateTime expiry)
        {
            lock (renewalLock)
            {
                var boundedExpiry = expiry < work.DeadlineUtc ? expiry : work.DeadlineUtc;
                if (boundedExpiry <= confirmedExpiry) return;
                confirmedExpiry = boundedExpiry;
                var remaining = confirmedExpiry - localClock.GetUtcNow().UtcDateTime - safetyMargin;
                lost.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
            }
        }

        async Task RenewAsync()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(7));
            while (await timer.WaitForNextTickAsync(stopRenewal.Token))
            {
                try
                {
                    var renewed = await client.RenewPostWorkAsync(lease.AttemptId,
                        new(authority, AuthorCheckProtocol.LeaseSeconds), stopRenewal.Token);
                    ConfirmRenewal(renewed);
                }
                catch (Exception ex) when (IsTransient(ex, stopRenewal.Token))
                {
                    // Keep the last confirmed deadline while retrying the heartbeat.
                }
                catch (Exception) when (!stopRenewal.IsCancellationRequested)
                {
                    await lost.CancelAsync();
                    return;
                }
            }
        }
    }

    private static PostWorkAuthority Authority(PostWorkLease lease)
        => new(lease.ExecutorId, lease.InstanceId, lease.LeaseId, lease.Fence, lease.AuthorityEpoch);

    public async Task RecoverAsync(PostWorkLease lease, string directory, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        ct = timeout.Token;
        if (!await CleanupAsync(lease, directory, ct))
            throw new IOException("Author-check recovery could not confirm cleanup.");
        var report = await ReadSettlementAsync(directory, Authority(lease), ct);
        await FinishAsync(lease, directory, report, ct);
    }

    private static bool IsTransient(Exception ex, CancellationToken ct)
        => !ct.IsCancellationRequested && (ex is HttpRequestException or OperationCanceledException
            || ex is TaskServerException { StatusCode: 408 or 429 or >= 500 });

    private static string SettlementPath(string directory) => directory + ".settlement.json";

    private static FileStreamOptions SettlementOptions(FileMode mode, int preallocationSize = 0)
    {
        var options = new FileStreamOptions
        {
            Mode = mode, Access = FileAccess.Write, BufferSize = 0, PreallocationSize = preallocationSize,
        };
        if (OperatingSystem.IsLinux())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return options;
    }

    private static async Task<bool> TrySaveSettlementAsync(string directory, AuthorCheckSettlement report,
        FileStream? recovery)
    {
        var saved = await TrySavePrimarySettlementAsync(directory, report);
        if (recovery is null) return saved;

        // Keep an independent copy even after promotion. The final path may become unreadable before a restart.
        try
        {
            recovery.Position = 0;
            await JsonSerializer.SerializeAsync(recovery, report);
            recovery.Flush(flushToDisk: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Author-check reserved checkpoint write failed: {0}", ex.GetType().Name);
            return saved;
        }
    }

    private static async Task<bool> TrySavePrimarySettlementAsync(string directory, AuthorCheckSettlement report)
    {
        var path = SettlementPath(directory);
        var temporary = path + ".tmp";
        var staged = false;
        try
        {
            await using (var file = new FileStream(temporary, SettlementOptions(FileMode.Create)))
            {
                await JsonSerializer.SerializeAsync(file, report);
                file.Flush(flushToDisk: true);
            }
            staged = true;
            File.Move(temporary, path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A fully written temporary file remains recoverable after a failed rename.
            Trace.TraceWarning("Author-check checkpoint promotion failed: {0}", ex.GetType().Name);
            return staged;
        }
    }

    private static async Task<AuthorCheckSettlement?> ReadSettlementAsync(
        string directory, PostWorkAuthority authority, CancellationToken ct)
    {
        var path = SettlementPath(directory);
        foreach (var candidate in new[] { path, path + ".tmp", path + ".reserve" })
        {
            if (Directory.Exists(candidate)) continue;
            try
            {
                await using var file = OpenCheckpoint(candidate);
                if (file is null || file.Length == 0) continue;
                var report = await JsonSerializer.DeserializeAsync<AuthorCheckSettlement>(file, cancellationToken: ct);
                if (report is not null && report.Authority == authority)
                    return report;
                Trace.TraceWarning("Author-check checkpoint is empty or belongs to another claim: {0}", candidate);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException)
            {
                // An interrupted write can leave an incomplete candidate.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("Author-check checkpoint read failed for {0}: {1}", candidate, ex.GetType().Name);
            }
        }
        return null;
    }

    // A FIFO, socket or device at a checkpoint path must not block recovery: open without
    // blocking and without following links, then accept only seekable (regular) files.
    private static FileStream? OpenCheckpoint(string path)
    {
        if (!OperatingSystem.IsLinux()) return File.OpenRead(path);
        const int ReadOnlyNonBlockingNoFollowCloexec = 0x800 | 0x20000 | 0x80000;
        var fd = open(path, ReadOnlyNonBlockingNoFollowCloexec);
        if (fd < 0)
        {
            var errno = Marshal.GetLastPInvokeError();
            if (errno == 2) throw new FileNotFoundException(null, path);
            throw new IOException($"open failed with errno {errno}");
        }
        var handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
        try
        {
            var file = new FileStream(handle, FileAccess.Read);
            if (file.CanSeek)
            {
                // Honour FileShare.None like File.OpenRead does (LOCK_SH | LOCK_NB).
                if (flock(fd, 1 | 4) == 0) return file;
                file.Dispose();
                throw new IOException($"Checkpoint is locked: {path}");
            }
            file.Dispose();
        }
        catch
        {
            handle.Dispose();
            throw;
        }
        Trace.TraceWarning("Author-check checkpoint is not a regular file: {0}", path);
        return null;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int flock(int fd, int operation);

    private async Task FinishAsync(PostWorkLease lease, string directory, AuthorCheckSettlement? report, CancellationToken ct)
    {
        if (report is not null)
        {
            try
            {
                await client.SettleAuthorCheckAsync(lease.AttemptId, report, ct);
                DeleteSettlement(directory);
                return;
            }
            catch (TaskServerException ex) when (ex.StatusCode is 404 or 409)
            {
                // The server may already have committed the result, or one of the fences expired.
            }
        }
        await client.ReleaseContainedAuthorCheckAsync(lease.AttemptId, Authority(lease), ct);
        DeleteSettlement(directory);
    }

    private static void DeleteSettlement(string directory)
    {
        var path = SettlementPath(directory);
        foreach (var candidate in new[] { path, path + ".tmp", path + ".reserve" })
        {
            if (Directory.Exists(candidate)) continue;
            try { File.Delete(candidate); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Settlement or containment already reached the authority.
                Trace.TraceWarning("Author-check checkpoint cleanup failed for {0}: {1}", candidate, ex.GetType().Name);
            }
        }
    }

    private async Task<bool> CleanupAsync(PostWorkLease lease, string directory, CancellationToken ct)
    {
        var name = PostWorkContainerCommand.Name(lease, Build);
        await PostWorkProcess.RunAsync(options.ContainerRuntime, ["rm", "-f", name],
            Path.GetTempPath(), TimeSpan.FromSeconds(15), ct);
        var remaining = await PostWorkProcess.RunAsync(options.ContainerRuntime,
            [.. PostWorkContainerCommand.RemoveByAttempt(lease), "--filter", "label=agent-studio.post-work.fence=" + lease.Fence],
            Path.GetTempPath(), TimeSpan.FromSeconds(10), ct);
        return remaining.ExitCode == 0 && string.IsNullOrWhiteSpace(remaining.Output)
            && PostWorkProcess.TryDeleteDirectory(directory, _ => { });
    }

    private const string TypedPlanScript = """
            exec 2>&1
            mkdir /tmp/work
            cp -R /snapshot/. /tmp/work
            cd /tmp/work
            while [ "$#" -gt 0 ]; do
                kind=$1
                target=$2
                shift 2
                printf "Author check step %s %s\n" "$kind" "$target"
                result=0
                case "$kind" in
                    dotnet-restore) dotnet restore "$target" --source /opt/author-check/feed -p:NuGetAudit=false || result=$? ;;
                    dotnet-build) dotnet build "$target" --source /opt/author-check/feed -p:NuGetAudit=false --disable-build-servers || result=$? ;;
                    dotnet-test) dotnet test "$target" --disable-build-servers -p:RestoreSources=/opt/author-check/feed -p:NuGetAudit=false || result=$? ;;
                    dotnet-format) dotnet format "$target" --no-restore --verify-no-changes || result=$? ;;
                    *) exit 125 ;;
                esac
                printf "Author check step exit %s %s\n" "$kind" "$result"
                [ "$result" -eq 0 ] || exit "$result"
            done
        """;

    private async Task<(int ExitCode, long? CpuMicroseconds)> ExecuteAsync(AuthorCheckWork work, PostWorkLease lease, string directory, DateTime deadline,
        AuthorCheckOutput output, List<AuthorCheckStepResult> steps, CancellationToken ct)
    {
        var profile = work.Profile;
        var path = Path.Combine(directory, "source");
        if (path.Contains(','))
            throw new InvalidDataException("The author-check staging path cannot contain a comma.");
        var typedSteps = profile.TypedPlan?.Steps ?? [new AuthorCheckStep("dotnet-build", profile.Solution)];
        if (work.Plan is null && (typedSteps.Count is < 1 or > 8 || typedSteps.Any(step =>
            !(AuthorCheckProtocol.IsTarget(step.Target, ".sln") || AuthorCheckProtocol.IsTarget(step.Target, ".csproj"))
            || !File.Exists(Path.Combine(path, step.Target)))))
            throw new InvalidDataException("An approved check target is absent from the snapshot or invalid.");
        var limits = lease.PhysicalGrant?.Limits;
        var memory = limits is null ? profile.MemoryMiB + "m"
            : Math.Min((long)profile.MemoryMiB << 20, limits.MemoryBytes).ToString(CultureInfo.InvariantCulture);
        var tasks = Math.Min(256, limits?.TasksMax ?? 256);
        var name = PostWorkContainerCommand.Name(lease, Build);
        var start = new ProcessStartInfo(options.ContainerRuntime)
        {
            CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        string[] runtimeArguments =
        [
            "run", "--pull=never",
            .. (lease.PhysicalGrant is null ? new[] { "--rm" } : []),
            "--name", name,
            "--label", "agent-studio.post-work.attempt=" + lease.AttemptId,
            "--label", "agent-studio.post-work.fence=" + lease.Fence,
            "--network=none", "--read-only", "--user=65532:65532", "--cap-drop=ALL",
            "--security-opt=no-new-privileges", "--pids-limit=" + tasks.ToString(CultureInfo.InvariantCulture), "--log-driver=none",
            "--cpus", (profile.HalfCores / 2.0).ToString("0.0", CultureInfo.InvariantCulture),
            "--memory", memory, "--memory-swap", memory,
            "--tmpfs", "/tmp:rw,nosuid,nodev,size=4g", "--env", "HOME=/tmp", "--env", "DOTNET_CLI_HOME=/tmp",
            "--env", "DOTNET_CLI_TELEMETRY_OPTOUT=1", "--env", "DOTNET_CLI_USE_MSBUILD_SERVER=0",
            "--env", "MSBUILDDISABLENODEREUSE=1", "--env", "NUGET_PACKAGES=/tmp/packages",
        ];
        foreach (var arg in runtimeArguments) start.ArgumentList.Add(arg);
        if (work.Plan is not null)
            foreach (var arg in new[]
            {
                "--cgroupns=private", "--env", "RestoreSources=/opt/author-check/feed", "--env", "NuGetAudit=false",
                "--env", "DOTNET_CLI_UI_LANGUAGE=en-US", "--env", "NPM_CONFIG_OFFLINE=true",
                "--env", "NPM_CONFIG_CACHE=/tmp/npm", "--env", "COREPACK_HOME=/opt/author-check/corepack",
                "--env", "COREPACK_ENABLE_NETWORK=0", "--env", "COREPACK_DEFAULT_TO_LATEST=0",
                "--env", "PLAYWRIGHT_BROWSERS_PATH=/opt/author-check/browsers",
                "--env", "PLAYWRIGHT_SKIP_BROWSER_DOWNLOAD=1",
            }) start.ArgumentList.Add(arg);
        foreach (var arg in new[]
        {
            "--mount", $"type=bind,src={path},dst=/snapshot,readonly",
            "--entrypoint", "/bin/sh", profile.Image, "-ec",
            """
            remaining=$(($1 - $(date +%s)))
            [ "$remaining" -gt 0 ] || exit 124
            shift
            exec /usr/bin/timeout --kill-after=5s "${remaining}s" /bin/sh -ec "$@"
            """,
            "author-check", new DateTimeOffset(deadline).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
        }) start.ArgumentList.Add(arg);
        if (work.Plan is { } plan)
        {
            foreach (var arg in AuthorCheckPlanExecution.Arguments(plan)) start.ArgumentList.Add(arg);
        }
        else
        {
            start.ArgumentList.Add(TypedPlanScript);
            start.ArgumentList.Add("author-check");
            foreach (var step in typedSteps)
            {
                start.ArgumentList.Add(step.Kind);
                start.ArgumentList.Add("./" + step.Target);
            }
        }
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Container runtime could not start.");
        using var kill = ct.Register(() => { try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } });
        // Drain step evidence through EOF even when the budget kills the process.
        // The step that was interrupted can then be reported without an exit.
        var evidence = work.Plan is { } stepPlan
            ? AuthorCheckPlanExecution.ReadStepsAsync(process.StandardOutput, stepPlan, steps, CancellationToken.None)
            : null;
        await Task.WhenAll((Task?)evidence ?? CopyAsync(process.StandardOutput.BaseStream),
            CopyAsync(process.StandardError.BaseStream), process.WaitForExitAsync(ct));
        if (steps.Count == 0 && lease.PhysicalGrant is { } grant
            && await PostWorkContainerCommand.ConfirmLaunchRefusalAsync(options.ContainerRuntime, name, process.ExitCode))
            throw new PhysicalLaunchException(grant, "The author-check container runtime refused the launch.");
        return (process.ExitCode, evidence is null ? null : await evidence);

        async Task CopyAsync(Stream stream)
        {
            var buffer = new byte[8192];
            while (await stream.ReadAsync(buffer, ct) is var count && count > 0)
                output.Add(buffer.AsSpan(0, count));
        }
    }
}

internal sealed class AuthorCheckOutput
{
    private readonly MemoryStream _retained = new();
    private long _omitted;

    public void Add(ReadOnlySpan<byte> block)
    {
        lock (_retained)
        {
            var count = Math.Min(block.Length, AuthorCheckProtocol.LogLimit - (int)_retained.Length);
            _retained.Write(block[..count]);
            _omitted += block.Length - count;
        }
    }

    public (byte[] Log, long Omitted, bool Redacted) Complete()
    {
        var retained = _retained.GetBuffer().AsSpan(0, (int)_retained.Length);
        var omitted = _omitted;
        if (omitted > 0)
        {
            // Count the partial line in source bytes, even if the cut splits a UTF-8 character.
            var end = retained.LastIndexOf((byte)'\n') + 1;
            omitted += retained.Length - end;
            retained = retained[..end];
        }
        return AuthorCheckLog.Sanitize(retained, omitted, ReviewCommandExitDiagnosis.RedactOutput);
    }
}
