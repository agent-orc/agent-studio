using System.Diagnostics;
using System.Globalization;
using AgentStudio.Pipeline;

namespace AgentStudio.Git;

public partial class GitService
{
    private const int IntegrationGitAttempts = 3;

    internal Func<ProcessStartInfo, string?, TimeSpan, CancellationToken, GitProcessResult> IntegrationGitForTesting { get; set; }
        = (start, stdin, timeout, ct) => GitProcessBoundary.Run(start, stdin, timeout, ct);

    private int IntegrationCommandTimeoutSeconds => Math.Clamp(
        _config.GetValue<int?>("GitNetwork:IntegrationCommandTimeoutSeconds")
        ?? (int)GitNetworkProcessRunner.DefaultTimeout.TotalSeconds, 1, 900);

    private GitProcessResult RunIntegrationGit(
        string root, string[] args, CancellationToken ct, string? stdin = null,
        IReadOnlyDictionary<string, string?>? environment = null,
        Func<TimeSpan, (bool Completed, string? Error)>? recover = null)
    {
        var initialSeconds = IntegrationCommandTimeoutSeconds;
        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var start = CreateGitStartInfo(root, args, stdin, environment);
            var timeout = TimeSpan.FromSeconds(initialSeconds * (1 << (attempt - 1)));
            var timer = Stopwatch.StartNew();
            var result = IntegrationGitForTesting(start, stdin, timeout, ct);
            if (result.FailureKind != GitProcessFailureKind.TimedOut)
            {
                ct.ThrowIfCancellationRequested();
                return result;
            }

            var elapsed = timer.Elapsed;
            var command = GitProcessBoundary.CommandLabel(start);
            var flag = command != "merge" ? "" : IsMergeFastForward(args) ? " --ff-only" : " --no-ff";
            var reason = DescribeIntegrationGitTimeout(command + flag, elapsed, timeout, attempt, IntegrationGitAttempts);
            if (recover is not null)
            {
                var recovery = recover(TimeSpan.FromSeconds(initialSeconds * 4));
                if (recovery.Error is not null)
                    throw new IntegrationGitTimeoutException($"{reason} {recovery.Error}");
                if (recovery.Completed)
                    return new GitProcessResult(0, string.Empty, string.Empty, GitProcessFailureKind.None);
            }
            if (attempt == IntegrationGitAttempts)
                throw new IntegrationGitTimeoutException(reason);

            var backoff = TimeSpan.FromSeconds(attempt);
            _logger.LogWarning("{Reason} Retrying the integration command in {BackoffSeconds} seconds",
                reason, backoff.TotalSeconds);
            if (ct.WaitHandle.WaitOne(backoff)) ct.ThrowIfCancellationRequested();
        }
    }

    private static string DescribeIntegrationGitTimeout(
        string command, TimeSpan elapsed, TimeSpan timeout, int attempt, int attempts)
    {
        var load = GateRunLedger.HostLoad()?.ToString("0.00", CultureInfo.InvariantCulture) ?? "unavailable";
        return FormattableString.Invariant(
            $"git {command} timed out after {elapsed.TotalSeconds:0.###} seconds (limit {timeout.TotalSeconds:0} seconds, attempt {attempt} of {attempts}, host load average {load}).");
    }

    private GitProcessResult RunIntegrationMerge(
        string root, string before, string source, string[] args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Finish the mutation and its recovery under the caller's integration lock.
        return RunIntegrationGit(root, args, CancellationToken.None, recover: recoveryTimeout =>
        {
            var head = ReadHeadShaAt(root);
            if (head is null)
                return (false, "The integration worktree HEAD could not be verified after the timeout.");

            var advanced = !string.Equals(head, before, StringComparison.OrdinalIgnoreCase);
            if (advanced)
            {
                // A hook or pipe drain can time out after Git already advanced HEAD.
                var completed = IsMergeFastForward(args)
                    ? string.Equals(head, source, StringComparison.OrdinalIgnoreCase)
                    : HasMergeParents(root, head, before, source, recoveryTimeout);
                if (!completed)
                    return (false, "The integration worktree HEAD changed unexpectedly during the timed-out merge.");
            }

            // Restore the clean worktree before retrying, or clear any merge
            // metadata if Git already committed the exact merge. A killed Git
            // may have updated tracked files before it published its index.
            var (_, resetError, resetCode) = RollbackGitArgs(root, "reset", "--hard", head);
            if (resetCode != 0)
                return (false, $"The integration worktree could not be restored after the timeout. {resetError.Trim()}");
            if (!advanced && IsLinkedWorktree(root))
            {
                // A kill before Git writes its index can leave new merge paths
                // untracked. The Studio integration slot started clean.
                var (_, cleanError, cleanCode) = RollbackGitArgs(root, "clean", "-fd", "-e", "node_modules");
                if (cleanCode != 0)
                    return (false, $"The integration worktree could not be cleaned after the timeout. {cleanError.Trim()}");
            }
            return (advanced, null);
        });
    }

    private static bool IsMergeFastForward(string[] args) => args is ["merge", "--ff-only", _];

    private static bool HasMergeParents(string root, string head, string first, string second, TimeSpan timeout)
    {
        var start = CreateGitStartInfo(root, ["rev-list", "--parents", "-n", "1", head], stdin: null, environment: null);
        var result = GitProcessBoundary.Run(start, timeout: timeout);
        var commits = result.StandardOutput.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return result.Success && commits.Length == 3
            && string.Equals(commits[1], first, StringComparison.OrdinalIgnoreCase)
            && string.Equals(commits[2], second, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class IntegrationGitTimeoutException(string reason) : TimeoutException(reason);
}
