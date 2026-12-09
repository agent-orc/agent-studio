using System.Diagnostics;
using AgentStudio.CliHosting.RuntimeAssets;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.OrchestrationDecisions;

namespace AgentRunner;

/// <summary>
/// The integration role (AGT-3061, AGT-W65 I11, D16 A): publishes accepted
/// deliveries to their project's integration ref while holding the project's
/// publication lease from the Task Server. The server decides when a delivery
/// is accepted and which lane follows the report; this host only merges and
/// publishes fast-forwards under an exact-target lease.
/// </summary>
public sealed class RemoteIntegrationDaemon
{
    private readonly RunnerOptions _options;
    private readonly TaskServerClient _client;
    private readonly Action<string> _log;
    private readonly TimeProvider _time;

    public RemoteIntegrationDaemon(RunnerOptions options, TaskServerClient client, Action<string> log,
        TimeProvider? time = null)
    {
        _options = options;
        _client = client;
        _log = log;
        _time = time ?? TimeProvider.System;
    }

    public async Task RunAsync(CancellationToken shutdown)
    {
        await _client.RegisterAsync(_options.RunnerName, IntegrationCapabilities.Executor, shutdown);
        using var heartbeatStop = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        var heartbeat = AdvertiseAsync(heartbeatStop.Token);
        try
        {
            await PollAsync(shutdown);
        }
        finally
        {
            heartbeatStop.Cancel();
            await heartbeat;
        }
    }

    private async Task AdvertiseAsync(CancellationToken ct)
    {
        long generation = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _client.AdvertiseCapabilitiesAsync(
                    [new AdvertisedCapabilityDto(IntegrationCapabilities.Executor, "executor")],
                    null, ++generation, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                _log($"integration heartbeat failed: {exception.GetType().Name}: {exception.Message}");
            }
            try { await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(_options.HeartbeatSeconds, 1, 60)), ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
        }
    }

    private async Task PollAsync(CancellationToken shutdown)
    {
        var root = Path.Combine(_options.StateDir, "integration");
        var diskAdmission = new RunnerDiskAdmission(_options);
        while (!shutdown.IsCancellationRequested)
        {
            try
            {
                var disk = diskAdmission.Observe();
                if (disk.Level == HostDiskPressureLevel.Critical)
                {
                    _log($"integration claim paused on {_options.Hostname}: {disk.Reason}");
                    await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, _options.PollSeconds)), shutdown);
                    continue;
                }
                var claim = await _client.ClaimIntegrationAsync(new IntegrationClaimRequest(
                    _options.RunnerId, _client.RunnerInstanceId), shutdown);
                if (claim is { Status: "claimed", Command: { } command, Lease: { } lease })
                {
                    var result = await PublishUnderLeaseAsync(command, lease, root, shutdown);
                    if (result is null)
                    {
                        // The server queues the command again once the lost lease expires.
                        _log($"integration {command.IntegrationId} for {command.TaskId}: publication lease lost; " +
                             "publication stopped without a report");
                        continue;
                    }
                    var report = await _client.ReportIntegrationAsync(command.IntegrationId,
                        new IntegrationReportRequest(lease.RunnerId, lease.InstanceId, lease.LeaseId, lease.Fence,
                            $"integration:{command.IntegrationId}:{lease.Fence}", result.Outcome,
                            result.IntegratedSha, result.Detail, result.RuntimeCompatibilityReceipt), shutdown);
                    _log($"integration {command.IntegrationId} for {command.TaskId}: {result.Outcome}; " +
                         $"lane {report.TaskState ?? "unchanged"}");
                    if (result.Outcome is IntegrationOutcomeKinds.BlockedFailingArea or IntegrationOutcomeKinds.RuntimeCompatibilityHeld)
                        await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, _options.PollSeconds)), shutdown);
                    continue;
                }
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, _options.PollSeconds)), shutdown);
            }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                // An unreported claim expires with its lease and is queued again.
                _log($"integration poll failed: {exception.GetType().Name}: {exception.Message}");
                try { await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, _options.PollSeconds)), shutdown); }
                catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { break; }
            }
        }
    }

    /// <summary>
    /// Publishes while a renewer keeps the publication lease alive. When the
    /// server refuses a renewal, or the lease expires without one, publication
    /// stops and nothing is reported: the fence already moved on.
    /// </summary>
    private async Task<IntegrationPublishResult?> PublishUnderLeaseAsync(
        IntegrationCommandDto command, PublicationLeaseDto lease, string root, CancellationToken shutdown)
    {
        using var leaseLoss = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        using var renewal = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        var renewer = new PublicationLeaseRenewer(
            (ttl, ct) => _client.RenewPublicationLeaseAsync(command.IntegrationId,
                new IntegrationLeaseRenewRequest(lease.RunnerId, lease.InstanceId, lease.LeaseId, lease.Fence, ttl), ct),
            _time, _log).RunAsync(lease, leaseLoss, renewal.Token);
        try
        {
            var develop = await _client.GetPostMergeStateAsync(command.ProjectId, leaseLoss.Token);
            var compatibility = new RuntimeAssetPublication(
                RunnerOptions.Env("RUNTIME_COMPATIBILITY_ARTIFACT_ROOT"),
                Path.Combine(_options.StateDir, "runtime-compatibility-receipts"),
                ct => _client.GetRuntimeReadersAsync(command.ProjectId, ct), typeof(RemoteIntegrationDaemon).Assembly);
            return await IntegrationPublisher.PublishAsync(command, lease.Fence, root, _log,
                leaseLoss.Token, develop, compatibility);
        }
        catch (OperationCanceledException) when (leaseLoss.IsCancellationRequested && !shutdown.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            renewal.Cancel();
            await renewer;
        }
    }
}

/// <summary>
/// Keeps one publication lease alive while its holder publishes. Renews at a
/// third of the lease lifetime; cancels <c>leaseLoss</c> when the server
/// refuses the fence or the lease ran out without a successful renewal.
/// Never throws: it returns when <c>stop</c> is cancelled.
/// </summary>
public sealed class PublicationLeaseRenewer(
    Func<int, CancellationToken, Task<PublicationLeaseDto>> renew,
    TimeProvider time,
    Action<string> log)
{
    private static readonly IReadOnlySet<string> LostLeaseCodes = new HashSet<string>(
        ["stale-fence", "publication-lease-expired", "publication-lease-missing"], StringComparer.Ordinal);

    public async Task RunAsync(PublicationLeaseDto lease, CancellationTokenSource leaseLoss, CancellationToken stop)
    {
        var ttlSeconds = Math.Max(1, (int)Math.Round((lease.ExpiresAt - lease.AcquiredAt).TotalSeconds));
        var interval = TimeSpan.FromSeconds(Math.Max(1, ttlSeconds / 3));
        var expiry = lease.ExpiresAt;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, time, stop);
                expiry = (await renew(ttlSeconds, stop)).ExpiresAt;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (TaskServerException exception) when (exception.ErrorCode is { } code && LostLeaseCodes.Contains(code))
            {
                log($"publication lease {lease.LeaseId} lost: {code}");
                leaseLoss.Cancel();
                return;
            }
            catch (Exception exception)
            {
                log($"publication lease {lease.LeaseId} renewal failed: {exception.GetType().Name}: {exception.Message}");
                if (time.GetUtcNow().UtcDateTime >= expiry)
                {
                    leaseLoss.Cancel();
                    return;
                }
            }
        }
    }
}

public sealed record IntegrationPublishResult(string Outcome, string? IntegratedSha, string Detail)
{
    public string? RuntimeCompatibilityReceipt { get; init; }
}

/// <summary>
/// Git side of one integration in a disposable repository: fetch the
/// integration ref and the fenced result ref, fast-forward or merge, and push
/// the new tip only under an exact-target lease. A tip that moved since the fetch is reported as
/// a stale base; the Task Server decides whether to retry.
/// </summary>
public static class IntegrationPublisher
{
    private const string TargetRef = "refs/remotes/publication/target";
    private const string ResultRef = "refs/remotes/publication/result";

    public static async Task<IntegrationPublishResult> PublishAsync(
        IntegrationCommandDto command, long fence, string root, Action<string> log, CancellationToken ct,
        PostMergeProjectState? develop = null, RuntimeAssetPublication? compatibility = null)
    {
        var branch = BranchRef(command.IntegrationRef);
        var repository = RepositoryCredentialRouting.RepositoryUrl(command.RepositoryUrl);
        var directory = Path.Combine(root, $"{SafeSegment(command.IntegrationId)}-{fence}");
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        Directory.CreateDirectory(directory);
        try
        {
            await Git(["init", "-q"], directory, ct);
            await Git(["fetch", "--no-tags", "-q", repository, $"+{branch}:{TargetRef}"], directory, ct);
            await Git(["fetch", "--no-tags", "-q", repository, $"+{command.ResultRef}:{ResultRef}"],
                directory, ct);
            var resultSha = (await Git(["rev-parse", ResultRef + "^{commit}"], directory, ct)).StdOut.Trim();
            if (!string.Equals(resultSha, command.ResultSha, StringComparison.OrdinalIgnoreCase))
                return new(IntegrationOutcomeKinds.Failed, null,
                    $"The result ref names {resultSha}, not the accepted {command.ResultSha}.");
            var target = (await Git(["rev-parse", TargetRef + "^{commit}"], directory, ct)).StdOut.Trim();
            if (await IsAncestorAsync(resultSha, target, directory, ct))
                return new(IntegrationOutcomeKinds.AlreadyIntegrated, target,
                    $"{branch} at {target} already contains {resultSha}.");
            if (!TestQuarantineLifecyclePolicy.MayIntegrateLineStop(develop?.LineStop, command.TaskId,
                (develop?.Incidents ?? []).Where(item => item.ResolvedAtUtc is null).Select(item => item.RepairCardId).ToArray()))
                return new(IntegrationOutcomeKinds.BlockedFailingArea, null, "Develop line stop: " + develop!.LineStop);
            var holds = HoldScopePolicy.ActiveHolds(develop?.Quarantines ?? [], DateTimeOffset.UtcNow);
            if (holds.Count > 0)
            {
                var mergeBase = (await Git(["merge-base", target, resultSha], directory, ct)).StdOut.Trim();
                var changed = (await Git(["diff", "--name-only", mergeBase, resultSha], directory, ct))
                    .StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                if (HoldScopePolicy.IntegrationBlock(changed, holds, command.TaskId) is { } reason)
                    return new(IntegrationOutcomeKinds.BlockedFailingArea, null, reason);
            }
            string tip;
            if (await IsAncestorAsync(target, resultSha, directory, ct))
                tip = resultSha;
            else
            {
                await Git(["checkout", "-q", "--detach", target], directory, ct);
                const string integrationEmail = "integration@agent-studio.invalid";
                var message = CommitCoAuthor.Apply(CommitCoAuthor.Normalize(command.CommitCoAuthor),
                    $"Integrate {command.TaskId} ({resultSha[..Math.Min(12, resultSha.Length)]})", integrationEmail);
                var merge = await ProcessRunner.RunAsync("git",
                    ["-c", "user.name=Agent Studio Integration", "-c", $"user.email={integrationEmail}",
                        "merge", "--no-ff", "--no-edit", "-m", message, resultSha],
                    workingDirectory: directory, ct: ct);
                if (!merge.Success)
                    return new(IntegrationOutcomeKinds.Conflict, null, OneLine(merge.StdOut + " " + merge.StdErr));
                tip = (await Git(["rev-parse", "HEAD"], directory, ct)).StdOut.Trim();
            }
            compatibility ??= new RuntimeAssetPublication(null, string.Empty,
                _ => throw new InvalidDataException("The deployed reader cohort is unavailable."), typeof(IntegrationPublisher).Assembly);
            var evidence = await compatibility.VerifyAsync((args, token) => ReadPublicationGitAsync(directory, args, token),
                branch, target, tip, ct);
            if (!evidence.Allowed)
                return new(evidence.ProjectDefinitionIncompatible ? IntegrationOutcomeKinds.ProjectDefinitionIncompatible
                    : IntegrationOutcomeKinds.RuntimeCompatibilityHeld, null, $"{evidence.Status}: {evidence.Detail}");

            // Both possible candidate topologies above are descendants of target.
            var push = await ProcessRunner.RunAsync("git",
                ["push", "-q", $"--force-with-lease={branch}:{target}", repository, $"{tip}:{branch}"],
                workingDirectory: directory, ct: ct);
            if (push.Success)
                return new(IntegrationOutcomeKinds.Integrated, tip, $"{branch} advanced from {target} to {tip}.")
                {
                    RuntimeCompatibilityReceipt = evidence.Receipt,
                };
            var error = OneLine(push.StdErr);
            return error.Contains("non-fast-forward", StringComparison.OrdinalIgnoreCase)
                   || error.Contains("stale info", StringComparison.OrdinalIgnoreCase)
                   || error.Contains("fetch first", StringComparison.OrdinalIgnoreCase)
                   || error.Contains("rejected", StringComparison.OrdinalIgnoreCase)
                ? new(IntegrationOutcomeKinds.StaleBase, null, error)
                : new(IntegrationOutcomeKinds.Failed, null, error);
        }
        catch (InvalidOperationException exception)
        {
            return new(IntegrationOutcomeKinds.Failed, null, OneLine(exception.Message));
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); }
            catch (IOException exception)
            {
                log($"integration workspace {directory} was not removed: {exception.Message}");
            }
            catch (UnauthorizedAccessException exception)
            {
                log($"integration workspace {directory} was not removed: {exception.Message}");
            }
        }
    }

    private static Task<byte[]> ReadPublicationGitAsync(string directory, string[] args, CancellationToken ct)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = directory, CreateNoWindow = true };
        start.Environment["GIT_NO_REPLACE_OBJECTS"] = "1";
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return RuntimeAssetProcess.ReadAsync(start, 8 * 1024 * 1024, ct);
    }

    internal static string BranchRef(string integrationRef)
    {
        var value = integrationRef.Trim();
        if (value.StartsWith("origin/", StringComparison.Ordinal)) value = value["origin/".Length..];
        return value.StartsWith("refs/", StringComparison.Ordinal) ? value : "refs/heads/" + value;
    }

    private static async Task<bool> IsAncestorAsync(string ancestor, string descendant, string directory,
        CancellationToken ct)
        => (await ProcessRunner.RunAsync("git", ["merge-base", "--is-ancestor", ancestor, descendant],
            workingDirectory: directory, ct: ct)).Success;

    private static async Task<ProcessResult> Git(IReadOnlyList<string> args, string directory, CancellationToken ct)
    {
        var result = await ProcessRunner.RunAsync("git", args, workingDirectory: directory, ct: ct);
        if (!result.Success)
            throw new InvalidOperationException($"git {args[0]} failed ({result.ExitCode}): {OneLine(result.StdErr)}");
        return result;
    }

    private static string SafeSegment(string value)
        => new(value.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-').ToArray());

    private static string OneLine(string value)
    {
        var line = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return line.Length > 2000 ? line[..2000] : line;
    }
}
