using System.Diagnostics;

namespace AgentStudio.Git;

/// <summary>
/// The one door every backend Git process passes through (AGT-3321, Git facts
/// S1). Before this, several sites started Git with their own
/// <see cref="Process.Start(ProcessStartInfo)"/>: their spawns were missing
/// from <see cref="GitProcessTelemetry"/>, the stale-lock guard could not see
/// them in <see cref="GitChildProcessRegistry"/>, and no read-request guard
/// could stop them. Each start here, in order:
/// <list type="number">
///   <item>asks <see cref="GitReadRequestGuard"/> whether the ambient request
///   may start Git (an unlisted GET throws in strict mode);</item>
///   <item>registers the child under its working directory;</item>
///   <item>waits for a slot of the ambient <see cref="GitProcessBudget"/> and
///   links its deadline (a no-op outside an index run);</item>
///   <item>runs the process through <see cref="GitNetworkProcessRunner"/>,
///   which hardens the configuration and bounds time and cancellation;</item>
///   <item>records the subcommand and duration in the telemetry scope, and a
///   reported missing or corrupt object in <see cref="GitObjectDamageReports"/>;</item>
///   <item>after a kill, removes the locks the command left that no other git
///   process can hold (AGT-3409).</item>
/// </list>
/// A caller that must own the <see cref="Process"/> itself (line streaming)
/// opens a <see cref="BeginIfGit"/> span around its own start instead.
/// <c>GitProcessBoundaryGuardTests</c> rejects any other Git start.
/// </summary>
internal static class GitProcessBoundary
{
    /// <summary>
    /// Bound for call sites that used to wait for Git without any limit (local
    /// index writes, clones). Long enough never to cut a healthy operation,
    /// finite so a hung child cannot hold its caller forever.
    /// </summary>
    internal static readonly TimeSpan LongOperationTimeout = TimeSpan.FromMinutes(30);

    internal static GitProcessResult Run(
        ProcessStartInfo startInfo,
        string? stdin = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var started = DateTime.UtcNow;
        GitProcessResult result;
        using (var span = Open(startInfo))
        using (GitProcessBudget.Acquire())
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, GitProcessBudget.Token))
        {
            result = GitNetworkProcessRunner.Run(startInfo, stdin, timeout, linked.Token);
            span.Complete(result.ExitCode, result.FailureKind, result.StandardError);
        }
        ReleaseLocksOfKilledCommand(startInfo, result.FailureKind, started);
        return result;
    }

    internal static GitBinaryProcessResult RunBinary(
        ProcessStartInfo startInfo,
        string? stdin,
        long maxOutputBytes,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var started = DateTime.UtcNow;
        GitBinaryProcessResult result;
        using (var span = Open(startInfo))
        using (GitProcessBudget.Acquire())
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, GitProcessBudget.Token))
        {
            result = GitNetworkProcessRunner.RunBinary(startInfo, stdin, maxOutputBytes, timeout, linked.Token);
            span.Complete(result.ExitCode, result.FailureKind, result.StandardError);
        }
        ReleaseLocksOfKilledCommand(startInfo, result.FailureKind, started);
        return result;
    }

    internal static async Task<GitProcessResult> RunAsync(
        ProcessStartInfo startInfo,
        string? stdin,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        Func<ProcessStartInfo, Process?>? startProcess = null,
        bool lowPriority = false)
    {
        var started = DateTime.UtcNow;
        GitProcessResult result;
        using (var span = Open(startInfo))
        using (await GitProcessBudget.AcquireAsync().ConfigureAwait(false))
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, GitProcessBudget.Token))
        {
            result = await GitNetworkProcessRunner.RunAsync(startInfo, stdin, timeout, linked.Token, startProcess, lowPriority)
                .ConfigureAwait(false);
            span.Complete(result.ExitCode, result.FailureKind, result.StandardError);
        }
        ReleaseLocksOfKilledCommand(startInfo, result.FailureKind, started);
        return result;
    }

    /// <summary>
    /// A git process the runner killed (timeout, cancellation) or lost (an
    /// exception after start) cannot release its locks: SIGKILL skips git's
    /// own lock cleanup. On 2026-11-01 a killed <c>git add</c> left
    /// <c>index.lock</c> in the workspace repository and every following write
    /// failed until the lock aged past the stale threshold (AGT-3409). This
    /// runs after the child left <see cref="GitChildProcessRegistry"/>, so the
    /// ownership probe only sees other git processes, and removes the locks the
    /// command wrote that none of them can hold.
    /// </summary>
    private static void ReleaseLocksOfKilledCommand(
        ProcessStartInfo startInfo, GitProcessFailureKind failure, DateTime startedUtc)
    {
        if (failure == GitProcessFailureKind.None) return;
        var directory = CommandDirectory(startInfo);
        if (directory is null) return;
        GitStaleLockGuard.ForKilledCommand().ReleaseKilledCommandLocks(directory, startedUtc, DateTime.UtcNow);
    }

    /// <summary>
    /// The directory git ran in: the working directory with every <c>-C</c>
    /// applied. Null for an explicit <c>--git-dir</c> (a bare repository has no
    /// index and its ref locks are the ref janitor's).
    /// </summary>
    internal static string? CommandDirectory(ProcessStartInfo startInfo)
    {
        var args = startInfo.ArgumentList;
        if (args.Any(arg => arg == "--git-dir" || arg.StartsWith("--git-dir=", StringComparison.Ordinal)))
            return null;
        try
        {
            var directory = string.IsNullOrWhiteSpace(startInfo.WorkingDirectory)
                ? Environment.CurrentDirectory : Path.GetFullPath(startInfo.WorkingDirectory);
            for (var index = 0; index + 1 < args.Count; index++)
            {
                if (args[index] != "-C") continue;
                directory = Path.GetFullPath(args[++index], directory);
            }
            return directory;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            AgentStudio.Shared.SilentCatch.Note(ex, "GitProcessBoundary: killed command directory is unresolvable");
            return null;
        }
    }

    /// <summary>Runs a binary, bidirectional Git protocol exchange without buffering packs.</summary>
    internal static async Task RunStreamingAsync(ProcessStartInfo startInfo, Stream input,
        Func<Stream, CancellationToken, Task> consumeOutput, CancellationToken cancellationToken)
    {
        using var span = BeginIfGit(startInfo);
        using var budget = await GitProcessBudget.AcquireAsync();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, GitProcessBudget.Token);
        deadline.CancelAfter(LongOperationTimeout);
        using var process = Process.Start(startInfo) ?? throw new IOException("Git did not start.");
        Task inputTask = PumpInputAsync();
        var errorTask = process.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await consumeOutput(process.StandardOutput.BaseStream, deadline.Token);
            await inputTask;
            await process.WaitForExitAsync(deadline.Token);
            span?.Complete(process.ExitCode, GitProcessFailureKind.None, await errorTask);
            if (process.ExitCode != 0) throw new IOException("Git protocol exchange failed.");
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            deadline.Cancel();
            try { await Task.WhenAll(inputTask, errorTask); }
            catch (Exception exception) when (exception is IOException or OperationCanceledException)
            {
                SilentCatch.Note(exception, "Git protocol streams closed");
            }
        }

        async Task PumpInputAsync()
        {
            try { await input.CopyToAsync(process.StandardInput.BaseStream, deadline.Token); }
            finally { process.StandardInput.Close(); }
        }
    }

    /// <summary>
    /// Opens a span if the caller is about to start a Git executable. The span hardens
    /// <paramref name="startInfo"/>, applies the read-request guard, registers the
    /// child and records telemetry on <see cref="GitProcessSpan.Complete"/> or
    /// dispose. Start the process only after this returns.
    /// </summary>
    internal static GitProcessSpan? BeginIfGit(ProcessStartInfo startInfo)
    {
        var executable = Path.GetFileName(startInfo.FileName);
        if (!string.Equals(executable, "git", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(executable, "git.exe", StringComparison.OrdinalIgnoreCase))
            return null;

        HostGitProcessHardening.Apply(startInfo);
        return Open(startInfo);
    }

    // The test host guards every backend clone here, including background jobs.
    internal static Action<ProcessStartInfo>? BeforeClone { get; set; }

    private static GitProcessSpan Open(ProcessStartInfo startInfo)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        var command = CommandLabel(startInfo);
        if (command == "clone") BeforeClone?.Invoke(startInfo);
        GitReadRequestGuard.OnGitProcessStarting(command);
        return new GitProcessSpan(startInfo, command, GitChildProcessRegistry.Track(startInfo.WorkingDirectory));
    }

    /// <summary>
    /// A short, low-cardinality label for one Git spawn: the subcommand (for
    /// example <c>status</c>, <c>merge-base</c>, <c>rev-parse</c>). Global
    /// options such as <c>-C &lt;path&gt;</c> and <c>-c key=value</c> are skipped, so
    /// a label never leaks a path, branch name or commit message into the logs.
    /// </summary>
    internal static string CommandLabel(ProcessStartInfo startInfo)
    {
        IReadOnlyList<string> args = startInfo.ArgumentList.Count > 0
            ? startInfo.ArgumentList
            : (startInfo.Arguments ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index < args.Count; index++)
        {
            var arg = args[index];
            if (arg is "-C" or "-c" or "--git-dir" or "--work-tree") { index++; continue; }
            if (arg.StartsWith('-')) continue;
            return arg;
        }
        return "git";
    }
}

/// <summary>One Git child between its guarded start and its recorded completion.</summary>
internal sealed class GitProcessSpan : IDisposable
{
    private readonly ProcessStartInfo _startInfo;
    private readonly IDisposable _tracked;
    private readonly long _started = Stopwatch.GetTimestamp();
    private int _completed;

    internal GitProcessSpan(ProcessStartInfo startInfo, string command, IDisposable tracked)
    {
        _startInfo = startInfo;
        Command = command;
        _tracked = tracked;
    }

    internal string Command { get; }

    internal void Complete(int exitCode, GitProcessFailureKind failureKind, string error)
    {
        GitObjectDamageReports.Observe(_startInfo, Command, error);
        Complete(exitCode, failureKind == GitProcessFailureKind.TimedOut,
            failureKind == GitProcessFailureKind.None ? null : $"{failureKind} (exit {exitCode}): {error}");
    }

    /// <summary>Records the finished process once; later calls are ignored.</summary>
    internal void Complete(int exitCode, bool timedOut = false, string? processFailure = null)
    {
        if (Interlocked.Exchange(ref _completed, 1) != 0) return;
        GitProcessTelemetry.Record(Command, (long)Stopwatch.GetElapsedTime(_started).TotalMilliseconds,
            exitCode, timedOut, processFailure);
    }

    /// <summary>A span disposed without completion records the start as failed (exit -1).</summary>
    public void Dispose()
    {
        Complete(-1);
        _tracked.Dispose();
    }
}
