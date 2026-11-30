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
        var pushRemote = string.IsNullOrWhiteSpace(options.GitPushRemote) ? options.GitRemote : options.GitPushRemote;
        var probes = new PendingGitProbeCleanup(options.WorkDir, pushRemote,
            $"refs/heads/runner-capability-probe/{GitWorkspace.SafeSegment(options.RunnerId)}/workflow-",
            deadlines, (args, token) => deadlines.RunAsync(args, probePath, token));
        string? pendingProbe = null;
        CancellationTokenSource? cleanup = null;
        FileStream? cloneLease = null;
        try
        {
            // Create the ownership record before clone can populate the directory.
            cloneLease = File.Open(cloneMarker, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            log($"runner-git-push-probe-started fetchRemote={options.GitRemote} pushRemote={(options.GitPushRemote ?? "same-as-fetch")}");
            var clone = await deadlines.RunAsync(
                ["clone", "--no-checkout", "--depth", "1", options.GitRemote, probePath], options.WorkDir, ct);
            if (!clone.Success) return Failed("fetch", clone);
            if (!string.IsNullOrWhiteSpace(options.GitPushRemote))
            {
                var pushUrl = await deadlines.RunAsync(
                    ["remote", "set-url", "--push", "origin", options.GitPushRemote], probePath, ct);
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

            var workflowProbeRef = pendingProbe = probes.Track();
            var workflowPush = await deadlines.RunAsync(["push", "origin", $"HEAD:{workflowProbeRef}"], probePath, ct);
            if (!workflowPush.Success)
            {
                if (IsWorkflowScopeFailure(workflowPush))
                {
                    probes.Forget(workflowProbeRef);
                    pendingProbe = null;
                    return new(
                        ReadyNoWorkflowScope,
                        WorkflowScopeFix(
                            $"contents push dry-run succeeded; workflow probe was rejected: {OneLine(workflowPush.StdErr)}"));
                }
                return Failed("workflow-push", workflowPush);
            }

            pendingProbe = null;
            cleanup = deadlines.BeginCleanup();
            var delete = await probes.DeleteAsync(workflowProbeRef, cleanup.Token);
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
            if (pendingProbe is not null)
                await probes.DeleteAfterFailureAsync(pendingProbe, log, budget.Token);

            // Schedule deletion even if remote cleanup used the entire wait budget.
            // The worker owns the lease until deletion finishes.
            if (cloneLease is { } lease)
                await WaitForCloneCleanupAsync(Task.Run(() => DeleteProbeClone(cloneMarker, lease, log)),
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
        => new(ReadOnly, $"{stage} failed ({result.ExitCode}): {OneLine(result.StdErr)}");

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
            "GitHub token can push repository contents but cannot modify .github/workflows. " +
            "Grant fine-grained Contents: Read and write plus Workflows: Read and write, " +
            "or classic repo plus workflow, update both credential URL forms, then restart the runner. " +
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
    Func<IReadOnlyList<string>, CancellationToken, Task<ProcessResult>> git)
{
    private readonly string _pending = Path.Combine(directory, ".git-probe-cleanup",
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{pushRemote}\n{refPrefix}"))));

    public string Track()
    {
        var reference = refPrefix + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(_pending);
        using var file = File.Open(Marker(reference), FileMode.CreateNew, FileAccess.Write);
        return reference;
    }

    public void Forget(string reference) => File.Delete(Marker(reference));

    public async Task<ProcessResult?> RepairAsync(CancellationToken ct)
    {
        if (!Directory.Exists(_pending)) return null;
        using var cleanup = deadlines.BeginCleanup(ct);
        foreach (var marker in Directory.EnumerateFiles(_pending, "*.pending"))
        {
            var id = Path.GetFileNameWithoutExtension(marker);
            if (!Guid.TryParseExact(id, "N", out _)) continue;
            var repair = await DeleteAsync(refPrefix + id, cleanup.Token, ct);
            if (!repair.Success) return repair;
        }
        return null;
    }

    public async Task<ProcessResult> DeleteAsync(string reference)
    {
        using var cleanup = deadlines.BeginCleanup();
        return await DeleteAsync(reference, cleanup.Token);
    }

    public async Task<ProcessResult> DeleteAsync(string reference, CancellationToken token,
        CancellationToken caller = default)
    {
        try
        {
            var result = await git(["push", "origin", $":{reference}"], token);
            if (!result.Success)
            {
                // A killed or rejected publish may have left no ref to delete.
                var check = await git(["ls-remote", "--exit-code", "--refs", pushRemote, reference], token);
                if (check.ExitCode != 2) return result;
            }
            Forget(reference);
            return new(0, result.StdOut, result.StdErr);
        }
        catch (OperationCanceledException ex) when (!caller.IsCancellationRequested && token.IsCancellationRequested)
        {
            throw deadlines.CleanupTimeout("delete probe ref", ex);
        }
    }

    public async Task DeleteAfterFailureAsync(string reference, Action<string> log, CancellationToken? token = null)
    {
        try
        {
            var result = token is { } budget
                ? await DeleteAsync(reference, budget)
                : await DeleteAsync(reference);
            if (!result.Success)
                log($"runner-git-probe-cleanup-pending ref={reference} error={result.StdErr.Trim()}");
        }
        catch (Exception ex)
        {
            log($"runner-git-probe-cleanup-pending ref={reference} error={ex.Message}");
        }
    }

    private string Marker(string reference) => Path.Combine(_pending, reference[refPrefix.Length..] + ".pending");
}
