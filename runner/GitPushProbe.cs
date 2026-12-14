using System.Security.Cryptography;
using System.Text;

namespace AgentRunner;

/// <summary>One startup proof that the daemon can publish run salvage before it accepts work.</summary>
public static class GitPushProbe
{
    public const string Ready = "ready";
    public const string ReadyNoWorkflowScope = "ready-no-workflow-scope";
    public const string ReadOnly = "read-only";
    public const string TokenRequirementsPath =
        "docs/operations/setup/linux-runner-host.md#token-requirements";
    private const string ClonePrefix = ".git-push-probe-";
    private const string CloneMarkerSuffix = ".clone-pending";

    public static GitPushProbeResult WithWorkspaceProof(
        GitPushProbeResult product, RepositoryAccessProof workspace)
        => workspace.Ready ? product : new(ReadOnly,
            $"Workspace repository access failed ({workspace.Status}); product fallback status was {product.Status}.");

    public static Task<GitPushProbeResult> RunAsync(RunnerOptions options, Action<string> log, CancellationToken ct)
        => RunAsync(options, log, RunnerGitDeadlines.FromEnvironment(), ct);

    internal static async Task<GitPushProbeResult> RunAsync(
        RunnerOptions options, Action<string> log, RunnerGitDeadlines deadlines, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(options.GitRemote))
            return new(ReadOnly, "RUNNER_GIT_REMOTE is required for the startup push probe.");

        Directory.CreateDirectory(options.WorkDir);
        using (var repair = deadlines.BeginCleanup(ct))
        {
            var token = repair.Token;
            await WaitForCloneCleanupAsync(
                Task.Run(() => RepairProbeClones(options.WorkDir, token, log), token),
                options.WorkDir, log, token);
        }
        ct.ThrowIfCancellationRequested();

        var probePath = Path.Combine(options.WorkDir, $"{ClonePrefix}{Guid.NewGuid():N}");
        var cloneMarker = probePath + CloneMarkerSuffix;
        var fetchRemote = RepositoryCredentialRouting.RepositoryUrl(options.GitRemote, options.EnrolledRepositoryIdentity);
        var pushRemote = string.IsNullOrWhiteSpace(options.GitPushRemote) ? fetchRemote
            : RepositoryCredentialRouting.RepositoryUrl(options.GitPushRemote, options.EnrolledRepositoryIdentity);
        var configuredPushRemote = string.IsNullOrWhiteSpace(options.GitPushRemote) ? options.GitRemote : options.GitPushRemote;
        var probes = new PendingGitProbeCleanup(options.WorkDir, pushRemote,
            $"refs/heads/runner-capability-probe/{GitWorkspace.SafeSegment(options.RunnerId)}/workflow-",
            deadlines, (args, token, onTerminationPending) =>
                deadlines.RunAsync(args, probePath, token, onTerminationPending: onTerminationPending),
            configuredPushRemote);
        PendingGitProbeCleanup.ProbeLease? pendingProbe = null;
        var deleteAttempted = false;
        CancellationTokenSource? cleanup = null;
        FileStream? cloneLease = null;
        try
        {
            // Create the ownership record before clone can populate the directory.
            cloneLease = File.Open(cloneMarker, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            log($"runner-git-push-probe-started fetchRemote={fetchRemote} pushRemote={pushRemote}");
            var clone = await deadlines.RunAsync(
                ["clone", "--no-checkout", "--depth", "1", fetchRemote, probePath], options.WorkDir, ct);
            if (!clone.Success) return Failed("fetch", clone);
            if (!string.IsNullOrWhiteSpace(options.GitPushRemote))
            {
                var pushUrl = await deadlines.RunAsync(
                    ["remote", "set-url", "--push", "origin", pushRemote], probePath, ct);
                if (!pushUrl.Success) return Failed("pushurl", pushUrl);
            }

            var probeRef = $"refs/heads/runner-capability-probe/{GitWorkspace.SafeSegment(options.RunnerId)}";
            if (await probes.RepairAsync(ct) is { } repairFailure)
                return Failed("previous workflow probe cleanup", repairFailure);
            var push = await deadlines.RunAsync(["push", "--dry-run", "origin", $"HEAD:{probeRef}"], probePath, ct);
            if (!push.Success) return Failed("push-dry-run", push);

            var checkout = await deadlines.RunAsync(["checkout", "--detach", "HEAD"], probePath, ct);
            if (!checkout.Success) return Failed("workflow-checkout", checkout);

            var workflowDirectory = Path.Combine(probePath, ".github", "workflows");
            Directory.CreateDirectory(workflowDirectory);
            var workflowPath = Path.Combine(
                workflowDirectory,
                $"agent-studio-token-scope-probe-{Guid.NewGuid():N}.yml");
            await File.WriteAllTextAsync(
                workflowPath,
                """
                name: Agent Studio token scope probe
                on:
                  workflow_dispatch:
                jobs:
                  scope-probe:
                    if: ${{ false }}
                    runs-on: ubuntu-latest
                    steps:
                      - run: echo "scope probe"
                """,
                ct);
            var add = await deadlines.RunAsync(["add", "--", ".github/workflows"], probePath, ct);
            if (!add.Success) return Failed("workflow-add", add);
            var commit = await deadlines.RunAsync(
                [
                    "-c", "user.name=Agent Studio Runner",
                    "-c", "user.email=runner@agent-studio.invalid",
                    "commit", "-m", "chore(runner): probe workflow token scope [skip ci]"
                ],
                probePath,
                ct);
            if (!commit.Success) return Failed("workflow-commit", commit);

            pendingProbe = probes.Track();
            var workflowProbeRef = pendingProbe.Reference;
            var workflowPush = await probes.PublishAsync(pendingProbe, "HEAD", ct);
            if (!workflowPush.Success)
            {
                if (IsWorkflowScopeFailure(workflowPush))
                {
                    return new(
                        ReadyNoWorkflowScope,
                        WorkflowScopeFix(
                            $"contents push dry-run succeeded; workflow probe was rejected: {FailureEvidence(workflowPush, 600)}"));
                }
                return Failed("workflow-push", workflowPush);
            }

            deleteAttempted = true;
            cleanup = deadlines.BeginCleanup();
            var delete = await probes.DeleteAsync(pendingProbe, cleanup.Token);
            if (!delete.Success) return Failed("workflow-probe-cleanup", delete);

            return new(
                Ready,
                $"contents push dry-run succeeded for {probeRef}; workflow push succeeded and {workflowProbeRef} was deleted");
        }
        catch (RunnerGitTimeoutException ex)
        {
            return new(ReadOnly, ex.Message) { TimedOutOperation = ex.Operation };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new(ReadOnly, $"probe exception: {OneLine(ex.Message)}");
        }
        finally
        {
            using var budget = cleanup ?? deadlines.BeginCleanup();
            using (pendingProbe)
            {
                if (pendingProbe is not null && !deleteAttempted)
                    await probes.DeleteAfterFailureAsync(pendingProbe, log, budget.Token);
            }

            // Schedule deletion even if remote cleanup used the entire wait budget.
            // The worker owns the lease until deletion finishes.
            if (cloneLease is { } lease)
                await WaitForCloneCleanupAsync(Task.Run(async () =>
                    {
                        using (lease)
                        {
                            await GitWorkspace.WaitForGitTerminationAsync(
                                GitWorkspace.SharedGitDirectory(probePath), CancellationToken.None);
                            DeleteProbeClone(cloneMarker, lease, log);
                        }
                    }),
                    probePath, log, budget.Token);
        }
    }

    private static async Task WaitForCloneCleanupAsync(
        Task cleanup, string path, Action<string> log, CancellationToken ct)
    {
        try { await cleanup.WaitAsync(ct); }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            log($"runner-git-push-probe-cleanup-pending path={path} error={OneLine(ex.Message)}");
        }
    }

    private static void RepairProbeClones(string directory, CancellationToken ct, Action<string> log)
    {
        foreach (var marker in Directory.EnumerateFiles(directory, $"{ClonePrefix}*{CloneMarkerSuffix}"))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(marker);
            if (!Guid.TryParseExact(name[ClonePrefix.Length..^CloneMarkerSuffix.Length], "N", out _))
                continue;
            FileStream lease;
            try { lease = File.Open(marker, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { continue; } // Another probe owns it or already removed it.
            DeleteProbeClone(marker, lease, log);
        }
    }

    private static void DeleteProbeClone(string marker, FileStream lease, Action<string> log)
    {
        var path = marker[..^CloneMarkerSuffix.Length];
        try
        {
            using (lease)
                ResilientDirectory.Delete(path);
            File.Delete(marker);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log($"runner-git-push-probe-cleanup-pending path={path} error={OneLine(ex.Message)}");
        }
    }

    private static GitPushProbeResult Failed(string stage, ProcessResult result)
        => new(ReadOnly, FormatFailure(stage, result));

    internal static string FormatFailure(string stage, ProcessResult result)
    {
        var prefix = $"{stage} failed ({result.ExitCode}): ";
        return prefix + FailureEvidence(result, 600 - prefix.Length);
    }

    private static string FailureEvidence(ProcessResult result, int budget)
    {
        var stderr = GitWorkspace.RedactGitOutput(result.StdErr);
        var stdout = GitWorkspace.RedactGitOutput(result.StdOut);
        var lines = (stderr + "\n" + stdout).Split(['\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(NormalizePushStatus).ToArray();
        var error = lines.LastOrDefault(line => line.StartsWith("error:", StringComparison.Ordinal));
        var evidence = lines.Where(line => IsRejection(line) || line.StartsWith("remote:", StringComparison.Ordinal))
            .ToArray();
        if (evidence.Length == 0)
        {
            var fallback = OneLine(string.IsNullOrWhiteSpace(stderr) ? stdout : stderr);
            return fallback.Length <= budget ? fallback : Cut(error ?? fallback, budget);
        }
        var full = string.Join(' ', evidence);
        if (error is not null) full += " " + error;
        if (full.Length <= budget) return full;

        // Reserve room for the first rejection and the final error before taking
        // progress or other rejections. Emit the selected lines in source order.
        var firstRejection = Array.FindIndex(evidence, IsRejection);
        var reserved = firstRejection >= 0 ? firstRejection : 0;
        var errorBudget = error is null ? 0 : Math.Min(error.Length,
            Math.Max(budget - evidence[reserved].Length - 1, budget / 2));
        if (error is not null) error = Cut(error, errorBudget);
        var remaining = budget - (error is null ? 0 : error.Length + 1);
        evidence[reserved] = Cut(evidence[reserved], remaining);
        remaining -= evidence[reserved].Length;
        var selected = new List<string>();
        for (var index = 0; index < evidence.Length; index++)
        {
            var line = evidence[index];
            if (index != reserved)
            {
                if (line.Length + 1 > remaining) continue;
                remaining -= line.Length + 1;
            }
            selected.Add(line);
        }
        if (error is not null) selected.Add(error);
        return string.Join(' ', selected);
    }

    private static bool IsRejection(string line)
        => line.StartsWith("! [rejected]", StringComparison.Ordinal)
            || line.StartsWith("! [remote rejected]", StringComparison.Ordinal);

    private static string NormalizePushStatus(string line)
    {
        if (!line.StartsWith("!\t", StringComparison.Ordinal)) return line;
        var fields = line.Split('\t', 3);
        if (fields.Length != 3) return line;
        var endOfStatus = fields[2].IndexOf(']') + 1;
        return endOfStatus == 0 ? line : $"! {fields[2][..endOfStatus]} {fields[1]}{fields[2][endOfStatus..]}";
    }

    private static string Cut(string value, int budget)
        => value.Length <= budget ? value : value[..(budget - 1)] + "…";

    public static bool IsWorkflowScopeFailure(ProcessResult result)
        => result.ExitCode != 0 && IsWorkflowScopeFailure($"{result.StdErr}\n{result.StdOut}");

    public static bool IsWorkflowScopeFailure(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var mentionsWorkflowPath =
            value.Contains(".github/workflows", StringComparison.OrdinalIgnoreCase);
        var mentionsWorkflowScope =
            value.Contains("workflow scope", StringComparison.OrdinalIgnoreCase)
            || value.Contains("workflows permission", StringComparison.OrdinalIgnoreCase)
            || value.Contains("workflow permission", StringComparison.OrdinalIgnoreCase);
        var isRefusal =
            value.Contains("refusing to allow", StringComparison.OrdinalIgnoreCase)
            || value.Contains("permission", StringComparison.OrdinalIgnoreCase)
            || value.Contains("not permitted", StringComparison.OrdinalIgnoreCase)
            || value.Contains("denied", StringComparison.OrdinalIgnoreCase);
        return mentionsWorkflowScope || mentionsWorkflowPath && isRefusal;
    }

    public static string WorkflowScopeFix(string? prefix = null)
    {
        const string fix =
            "The repository token has the expected contents-only scope. " +
            "For a workflow delivery, mark the card changing-ci and have a human review the retained attempt " +
            "for publication by the platform. " +
            $"See {TokenRequirementsPath}.";
        return string.IsNullOrWhiteSpace(prefix) ? fix : $"{prefix.Trim()} {fix}";
    }

    private static string OneLine(string value) => value.Replace('\r', ' ').Replace('\n', ' ').Trim();
}

public sealed record GitPushProbeResult(string Status, string Detail)
{
    public RunnerGitOperation? TimedOutOperation { get; init; }
    public bool CanPush => Status is GitPushProbe.Ready or GitPushProbe.ReadyNoWorkflowScope;
    public bool CanPushWorkflows => Status == GitPushProbe.Ready;
}

/// <summary>Records a probe ref before publication so an interrupted push can be cleaned up later.</summary>
internal sealed class PendingGitProbeCleanup(
    string directory, string pushRemote, string refPrefix, RunnerGitDeadlines deadlines,
    Func<IReadOnlyList<string>, CancellationToken, Action<Task>?, Task<ProcessResult>> git,
    string? markerRemote = null)
{
    private readonly string _pending = Path.Combine(directory, ".git-probe-cleanup",
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{markerRemote ?? pushRemote}\n{refPrefix}"))));

    public ProbeLease Track()
    {
        var reference = refPrefix + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(_pending);
        var marker = Path.Combine(_pending, reference[refPrefix.Length..] + ".pending");
        var file = File.Open(marker, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        return new ProbeLease(reference, marker, file);
    }

    public async Task<ProcessResult> PublishAsync(ProbeLease lease, string sourceRef, CancellationToken ct)
    {
        var result = await git(["push", "origin", "--porcelain", $"{sourceRef}:{lease.Reference}"], ct,
            lease.RecordTermination);
        // A transport failure can return a nonzero exit code without a remote reply.
        if (result.Success ||
            GitSalvageRefStore.ParsePushStatuses(result.StdOut).TryGetValue(lease.Reference, out var status) &&
            status?.StartsWith("[remote rejected]", StringComparison.Ordinal) == true)
            lease.RecordPublishSettled();
        return result;
    }

    public async Task<ProcessResult?> RepairAsync(CancellationToken ct)
    {
        if (!Directory.Exists(_pending)) return null;
        using var cleanup = deadlines.BeginCleanup(ct);
        foreach (var marker in Directory.EnumerateFiles(_pending, "*.pending"))
        {
            var id = Path.GetFileNameWithoutExtension(marker);
            if (!Guid.TryParseExact(id, "N", out _)) continue;
            ct.ThrowIfCancellationRequested();
            if (cleanup.IsCancellationRequested)
                throw deadlines.CleanupTimeout("repair probe refs", new OperationCanceledException(cleanup.Token));
            FileStream file;
            try { file = File.Open(marker, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { continue; } // Owned by a live probe or already removed.
            using var lease = new ProbeLease(refPrefix + id, marker, file);
            var repair = await DeleteCoreAsync(lease, cleanup.Token, ct);
            if (repair is { Success: false }) return repair;
        }
        return null;
    }

    public async Task<ProcessResult> DeleteAsync(ProbeLease lease)
    {
        using var cleanup = deadlines.BeginCleanup();
        return await DeleteAsync(lease, cleanup.Token);
    }

    public async Task<ProcessResult> DeleteAsync(ProbeLease lease, CancellationToken token)
        => await DeleteCoreAsync(lease, token, CancellationToken.None)
            ?? new(1, "", "probe ref absent but its publication was never answered");

    // A null result leaves an unconfirmed publish pending without blocking a new probe.
    private async Task<ProcessResult?> DeleteCoreAsync(ProbeLease lease, CancellationToken token,
        CancellationToken caller)
    {
        try
        {
            if (!lease.PublisherStopped)
                return new(1, "", "probe publisher has not exited");

            if (!lease.PublishSettled)
            {
                // Git can report a successful deletion of an already absent ref.
                // Verify this one-shot publication landed before trying to delete it.
                var check = await FindRefAsync(lease, token);
                if (check.ExitCode == 2) return null;
                if (!check.Success) return check;
                lease.RecordPublishSettled();
            }

            var result = await git(["push", "origin", $":{lease.Reference}"], token, null);
            if (!result.Success)
            {
                // A rejected publish or a previous cleanup may have left no ref to delete.
                var check = await FindRefAsync(lease, token);
                if (check.ExitCode != 2) return result;
            }
            lease.Complete();
            return new(0, result.StdOut, result.StdErr);
        }
        catch (OperationCanceledException ex) when (!caller.IsCancellationRequested && token.IsCancellationRequested)
        {
            throw deadlines.CleanupTimeout("delete probe ref", ex);
        }
    }

    private Task<ProcessResult> FindRefAsync(ProbeLease lease, CancellationToken token)
        => git(["ls-remote", "--exit-code", "--refs", pushRemote, lease.Reference], token, null);

    public async Task DeleteAfterFailureAsync(ProbeLease lease, Action<string> log, CancellationToken? token = null)
    {
        try
        {
            var result = token is { } budget
                ? await DeleteAsync(lease, budget)
                : await DeleteAsync(lease);
            if (!result.Success)
                log($"runner-git-probe-cleanup-pending ref={lease.Reference} error={result.StdErr.Trim()}");
        }
        catch (Exception ex)
        {
            log($"runner-git-probe-cleanup-pending ref={lease.Reference} error={ex.Message}");
        }
    }

    internal sealed class ProbeLease(string reference, string marker, FileStream file)
        : IDisposable
    {
        // The previous format wrote 1 after observing absence, while publication was still uncertain.
        private const byte SettledMarker = 2;
        private Task _stopped = Task.CompletedTask;

        public string Reference { get; } = reference;
        public bool PublisherStopped => _stopped.IsCompletedSuccessfully;
        public bool PublishSettled
        {
            get
            {
                file.Position = 0;
                return file.ReadByte() == SettledMarker;
            }
        }

        public void RecordTermination(Task stopped) => _stopped = stopped;

        public void RecordPublishSettled()
        {
            file.Position = 0;
            file.WriteByte(SettledMarker);
            file.Flush(flushToDisk: true);
        }

        public void Complete()
        {
            file.Dispose();
            // Windows requires the exclusive handle to be closed before unlink.
            // Another repair can only repeat an idempotent delete at this point.
            File.Delete(marker);
        }

        public void Dispose()
        {
            if (PublisherStopped)
                file.Dispose();
            else
                _ = CloseAfterExitAsync();
        }

        private async Task CloseAfterExitAsync()
        {
            await _stopped;
            file.Dispose();
        }
    }
}
