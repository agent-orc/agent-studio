using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentRunner;

internal sealed class AuthorCheckWorker(
    TaskServerClient client, PostWorkHostOptions options, string baseRepository, TimeProvider? clock = null)
{
    private static readonly PostWorkStep Build = new("author-check-build", "dotnet", [], 1200);
    // JSON stores the bounded log as Base64. Leave room for the settlement metadata.
    private const int SettlementReservationBytes = AuthorCheckProtocol.LogLimit * 2;

    public static bool Configured
        => OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RUNNER_AUTHOR_CHECK_BASE"));

    public async Task<PostWorkClaimRequest> AdvertiseAsync(PostWorkClaimRequest request, string stateDir, CancellationToken ct)
    {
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
                AcceptAuthorCheckPlans = true,
            }
            : request;
    }

    public async Task RunAsync(AuthorCheckWork work, string grant, PostWorkLease lease, string directory, CancellationToken shutdown)
    {
        var authority = Authority(lease);
        using var lost = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        var watch = Stopwatch.StartNew();
        var safetyMargin = TimeSpan.FromSeconds(3);
        SetLocalDeadline(lease.ExpiresAt);
        using var stopRenewal = CancellationTokenSource.CreateLinkedTokenSource(lost.Token);
        var renew = RenewAsync();
        var output = new AuthorCheckOutput();
        var steps = new List<AuthorCheckStepResult>();
        using var execution = CancellationTokenSource.CreateLinkedTokenSource(lost.Token);
        var budget = work.Plan is { } named
            ? TimeSpan.FromSeconds(named.TimeoutSeconds) -
                TimeSpan.FromTicks(Math.Max(0, ((clock ?? TimeProvider.System).GetUtcNow().UtcDateTime - lease.AcquiredAt).Ticks))
            : TimeSpan.FromSeconds(work.Profile.TimeoutSeconds);
        string status;
        int? exit = null;
        FileStream? recovery = null;
        try
        {
            try
            {
                Directory.CreateDirectory(directory);
                if (work.Profile.Image != options.Image || work.Profile.HalfCores != lease.GrantHalfCores)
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
                    var remaining = budget - watch.Elapsed;
                    if (remaining <= TimeSpan.Zero) execution.Cancel();
                    else execution.CancelAfter(remaining);
                }
                execution.Token.ThrowIfCancellationRequested();
                var bundle = Path.Combine(directory, "source.bundle");
                await client.DownloadAuthorCheckSourceAsync(lease.AttemptId, new(authority, grant), work.Snapshot.Bytes, bundle, execution.Token);
                await AuthorCheckGit.VerifyAndMaterializeAsync(baseRepository, directory, work.Snapshot, execution.Token);
                // Reserve an independent checkpoint before starting a build we must be able to report.
                recovery = new FileStream(SettlementPath(directory) + ".reserve", SettlementOptions(
                    FileMode.CreateNew, SettlementReservationBytes));
                recovery.Flush(flushToDisk: true);
                // Refresh authority after import, immediately before a command can start.
                var renewed = await client.RenewPostWorkAsync(lease.AttemptId, new(authority, AuthorCheckProtocol.LeaseSeconds), execution.Token);
                SetLocalDeadline(renewed.ExpiresAt);
                var remainingBudget = work.Plan is null ? budget : budget - watch.Elapsed;
                exit = await ExecuteAsync(work, lease, directory, remainingBudget, output, steps, execution.Token);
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
                    && (steps.Count != completedPlan.Steps.Count || steps.Any(step => step.ExitCode != 0)
                        || (completedPlan.TestClass is not null && !steps.Any(step => step.TestsMatched == true))))
                    throw new InvalidDataException("The named check finished without complete step evidence.");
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
                work.Plan is null ? null : steps);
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

        void SetLocalDeadline(DateTime expiry)
        {
            var remaining = expiry - (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime - safetyMargin;
            lost.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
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
                    SetLocalDeadline(renewed.ExpiresAt);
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
        var report = await ReadSettlementAsync(directory, ct);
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
            if (staged || recovery is null) return staged;
            Trace.TraceWarning("Author-check checkpoint write failed; using reserved storage: {0}", ex.GetType().Name);
        }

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
            return false;
        }
    }

    private static async Task<AuthorCheckSettlement?> ReadSettlementAsync(string directory, CancellationToken ct)
    {
        var path = SettlementPath(directory);
        // A populated reservation holds the report when the normal path failed.
        foreach (var candidate in new[] { path + ".reserve", path, path + ".tmp" })
        {
            if (Directory.Exists(candidate)) continue;
            try
            {
                await using var file = File.OpenRead(candidate);
                if (file.Length == 0) continue;
                if (await JsonSerializer.DeserializeAsync<AuthorCheckSettlement>(file, cancellationToken: ct) is { } report)
                    return report;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException)
            {
                // An interrupted write can leave an incomplete candidate.
            }
        }
        return null;
    }

    private async Task FinishAsync(PostWorkLease lease, string directory, AuthorCheckSettlement? report, CancellationToken ct)
    {
        var authority = Authority(lease);
        if (report is not null)
        {
            if (report.Authority != authority)
                throw new InvalidDataException("The saved author-check report belongs to another claim.");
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
        await client.ReleaseContainedAuthorCheckAsync(lease.AttemptId, authority, ct);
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
        var remaining = await PostWorkProcess.RunAsync(options.ContainerRuntime, PostWorkContainerCommand.RemoveByAttempt(lease),
            Path.GetTempPath(), TimeSpan.FromSeconds(10), ct);
        return remaining.ExitCode == 0 && string.IsNullOrWhiteSpace(remaining.Output)
            && PostWorkProcess.TryDeleteDirectory(directory, _ => { });
    }

    private async Task<int> ExecuteAsync(AuthorCheckWork work, PostWorkLease lease, string directory, TimeSpan remaining,
        AuthorCheckOutput output, List<AuthorCheckStepResult> steps, CancellationToken ct)
    {
        var profile = work.Profile;
        var path = Path.Combine(directory, "source");
        if (path.Contains(','))
            throw new InvalidDataException("The author-check staging path cannot contain a comma.");
        if (work.Plan is null && !File.Exists(Path.Combine(path, profile.Solution)))
            throw new InvalidDataException("The approved solution is absent from the snapshot.");
        if (remaining <= TimeSpan.Zero) return 124;
        var start = new ProcessStartInfo(options.ContainerRuntime)
        {
            CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        foreach (var arg in new[]
        {
            "run", "--pull=never", "--rm", "--name", PostWorkContainerCommand.Name(lease, Build),
            "--label", "agent-studio.post-work.attempt=" + lease.AttemptId,
            "--label", "agent-studio.post-work.fence=" + lease.Fence,
            "--network=none", "--read-only", "--user=65532:65532", "--cap-drop=ALL",
            "--security-opt=no-new-privileges", "--pids-limit=256", "--log-driver=none",
            "--cpus", (profile.HalfCores / 2.0).ToString("0.0", CultureInfo.InvariantCulture),
            "--memory", profile.MemoryMiB + "m", "--memory-swap", profile.MemoryMiB + "m",
            "--tmpfs", "/tmp:rw,nosuid,nodev,size=4g", "--env", "HOME=/tmp", "--env", "DOTNET_CLI_HOME=/tmp",
            "--env", "DOTNET_CLI_TELEMETRY_OPTOUT=1", "--env", "DOTNET_CLI_USE_MSBUILD_SERVER=0",
            "--env", "MSBUILDDISABLENODEREUSE=1", "--env", "NUGET_PACKAGES=/tmp/packages",
        }) start.ArgumentList.Add(arg);
        if (work.Plan is not null)
            foreach (var arg in new[]
            {
                "--env", "RestoreSources=/opt/author-check/feed", "--env", "NuGetAudit=false",
                "--env", "DOTNET_CLI_UI_LANGUAGE=en-US", "--env", "NPM_CONFIG_OFFLINE=true",
                "--env", "NPM_CONFIG_CACHE=/tmp/npm", "--env", "COREPACK_HOME=/opt/author-check/corepack",
                "--env", "COREPACK_ENABLE_NETWORK=0", "--env", "COREPACK_DEFAULT_TO_LATEST=0",
                "--env", "PLAYWRIGHT_BROWSERS_PATH=/opt/author-check/browsers",
                "--env", "PLAYWRIGHT_SKIP_BROWSER_DOWNLOAD=1",
            }) start.ArgumentList.Add(arg);
        foreach (var arg in new[]
        {
            "--mount", $"type=bind,src={path},dst=/snapshot,readonly",
            "--entrypoint", "/usr/bin/timeout", profile.Image, "--kill-after=5s",
            remaining.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture) + "s", "/bin/sh", "-ec",
        }) start.ArgumentList.Add(arg);
        var command = work.Plan is { } plan ? AuthorCheckPlanExecution.Arguments(plan) :
        [
            "exec 2>&1; mkdir /tmp/work; cp -R /snapshot/. /tmp/work; cd /tmp/work; " +
            "exec dotnet build \"$1\" --source /opt/author-check/feed -p:NuGetAudit=false --disable-build-servers",
            "author-check", "./" + profile.Solution,
        ];
        foreach (var arg in command) start.ArgumentList.Add(arg);
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Container runtime could not start.");
        using var kill = ct.Register(() => { try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } });
        // Drain step evidence through EOF even when the budget kills the process.
        // The step that was interrupted can then be reported without an exit.
        var stdout = work.Plan is { } stepPlan
            ? AuthorCheckPlanExecution.ReadStepsAsync(process.StandardOutput, stepPlan, steps, CancellationToken.None)
            : CopyAsync(process.StandardOutput.BaseStream);
        await Task.WhenAll(stdout, CopyAsync(process.StandardError.BaseStream),
            process.WaitForExitAsync(ct));
        return process.ExitCode;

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
        var text = Encoding.UTF8.GetString(_retained.ToArray());
        // Discard a partial line at the ceiling so a truncated secret is never published.
        if (_omitted > 0 && !text.EndsWith('\n'))
        {
            var end = text.LastIndexOf('\n') + 1;
            _omitted += Encoding.UTF8.GetByteCount(text.AsSpan(end));
            text = text[..end];
        }
        var lines = text.Split('\n');
        var redacted = false;
        for (var index = 0; index < lines.Length; index++)
        {
            var original = lines[index];
            if (original.Length > 16 * 1024)
            {
                _omitted += Encoding.UTF8.GetByteCount(original);
                lines[index] = "[oversized line withheld]";
            }
            else
                lines[index] = ReviewCommandExitDiagnosis.RedactOutput(original);
            redacted |= lines[index] != original;
        }
        var bytes = Encoding.UTF8.GetBytes(string.Join('\n', lines));
        if (bytes.Length > AuthorCheckProtocol.LogLimit)
            return (Encoding.UTF8.GetBytes("[log withheld after redaction exceeded the retention limit]\n"),
                _omitted + _retained.Length, true);
        return (bytes, _omitted, redacted);
    }
}
