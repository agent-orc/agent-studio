using System.Diagnostics;

namespace AgentRunner;

/// <summary>Result of running a child process to completion.</summary>
public sealed record ProcessResult(
    int ExitCode,
    string StdOut,
    string StdErr,
    int? Signal = null)
{
    public bool Success => ExitCode == 0;
    internal string? RunnerFailureReason { get; init; }
    internal AgentStudio.TaskServer.Contracts.ReviewTestRunEvidenceDto? ReviewTestRun { get; init; }
    internal string? ReviewTestReportPath { get; init; }
    /// <summary>How the provider call of a review agent ended, decided before its frames are reduced to the reply.</summary>
    internal string? ProviderCause { get; init; }
    /// <summary>
    /// AGT-5237: the main process exited, but a descendant kept the redirected
    /// output open past the caller's drain bound. The result carries the main
    /// process's exit code and the output read until then.
    /// </summary>
    internal bool OutputDrainExpired { get; init; }
}

/// <summary>
/// Minimal cross-platform process spawner for Git, verification, SSH, and
/// operational probes. Coding-agent CLIs run only through CodingAgentRunner.
/// </summary>
public static class ProcessRunner
{
    internal static Task<ProcessResult> InitializeGitRepositoryAsync(string directory, CancellationToken ct)
        => RunAsync("git", ["init", "-q"], workingDirectory: directory, ct: ct);

    // A single agent run can stream unbounded output (full-file dumps, large
    // diffs). The daemon lives for days across many such runs, so the retained
    // copy must be capped: keep only the tail of each stream under a hard byte
    // budget. The tail is all the caller needs - the terminal sentinel and the
    // final summary an agent signs off with are emitted last, so a bounded tail
    // keeps SentinelScanner's final-agent-reply scan available while a runaway run
    // can no longer grow the runner's heap without bound.
    private const int StdOutBudgetChars = 2 * 1024 * 1024; // ~2 MB tail
    private const int StdErrBudgetChars = 256 * 1024;      // ~256 KB tail (diagnostics only)

    public static async Task<ProcessResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        string? stdin = null,
        Action<string>? onStdOut = null,
        Action<string>? onStdErr = null,
        IReadOnlyDictionary<string, string?>? environment = null,
        bool clearEnvironment = false,
        bool isolateProcessGroup = false,
        Action<int>? onStarted = null,
        CancellationToken ct = default,
        TimeSpan? terminationBudget = null,
        Action<Task>? onTerminationPending = null,
        Stream? stdoutDestination = null,
        TimeSpan? outputDrainAfterExit = null)
    {
        ct.ThrowIfCancellationRequested();
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin != null,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory,
        };
        if (clearEnvironment) psi.Environment.Clear();
        foreach (var arg in arguments) psi.ArgumentList.Add(arg);
        if (isolateProcessGroup && OperatingSystem.IsLinux())
            IsolateLinuxProcessGroup(psi);
        if (environment != null)
            foreach (var (key, value) in environment)
                psi.Environment[key] = value;
        // A cleared environment means the caller selected its own credential.
        if (!clearEnvironment && fileName == "git")
            RepositoryCredentialRouting.Apply(psi.Environment);
        // AGT-3005: applied last so neither a cleared environment nor a caller
        // value can re-enable a reusable build node that outlives the run.
        WorkerBuildServerHygiene.ApplyTo(psi.Environment);

        var process = new Process { StartInfo = psi };
        var disposeOnReturn = true;
        // Each stream has one reader. WaitForExitAsync waits for redirected EOF
        // as well as process exit, so only a completed wait can read the buffers.
        var outBuf = new BoundedOutputBuffer(StdOutBudgetChars);
        var errBuf = new BoundedOutputBuffer(StdErrBudgetChars);

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (outBuf) outBuf.Append(e.Data);
            onStdOut?.Invoke(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (errBuf) errBuf.Append(e.Data);
            onStdErr?.Invoke(e.Data);
        };
        // AGT-5237: the exit of the main process is observed apart from pipe EOF,
        // which a descendant that inherited the output can hold open indefinitely.
        var drain = stdoutDestination is null ? outputDrainAfterExit : null;
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (drain is not null)
        {
            process.EnableRaisingEvents = true;
            process.Exited += (_, _) => exited.TrySetResult();
        }

        Task? copyStdout = null;
        try
        {
            if (!process.Start())
                throw new InvalidOperationException($"Failed to start process '{fileName}'.");

            if (stdoutDestination is null)
                process.BeginOutputReadLine();
            else
                copyStdout = CopyStdoutAsync(process, stdoutDestination, isolateProcessGroup, ct);
            process.BeginErrorReadLine();
            // Handed out before the first await so a caller-owned watchdog can watch
            // the whole tree from the moment it exists.
            onStarted?.Invoke(process.Id);

            if (stdin != null)
            {
                try
                {
                    await process.StandardInput.WriteAsync(stdin.AsMemory(), ct);
                    await process.StandardInput.FlushAsync(ct);
                    process.StandardInput.Close();
                }
                catch (IOException)
                {
                    // A child may close stdin after producing its result.
                }
            }

            if (drain is { } bound && !await WaitForOutputAsync(process, exited.Task, bound, ct))
            {
                // The command is over. End the descendants that still hold its output
                // where the process group reaches them, and keep what was read.
                TryKill(process, process.Id, isolateProcessGroup);
                process.CancelOutputRead();
                process.CancelErrorRead();
                lock (outBuf) lock (errBuf)
                    return new ProcessResult(process.ExitCode, outBuf.ToString(), errBuf.ToString())
                    { OutputDrainExpired = true };
            }
            await process.WaitForExitAsync(ct);
            if (copyStdout is not null) await copyStdout;
            return new ProcessResult(process.ExitCode, outBuf.ToString(), errBuf.ToString());
        }
        catch (OperationCanceledException)
        {
            using var cleanup = new CancellationTokenSource(
                terminationBudget ?? TimeSpan.FromSeconds(3));
            var pid = process.Id;
            var stopped = Task.Run(() => StopAsync(process, pid, isolateProcessGroup,
                confirmGroupExit: onTerminationPending is not null));
            try
            {
                await stopped.WaitAsync(cleanup.Token);
                await process.WaitForExitAsync(cleanup.Token);
            }
            catch (OperationCanceledException) when (cleanup.IsCancellationRequested)
            {
                // Keep the process handle alive for exit observation. Pipe EOF
                // can lag exit and must never extend the caller's wait budget.
                if (copyStdout is null) process.CancelOutputRead();
                process.CancelErrorRead();
                disposeOnReturn = false;
                _ = Task.Run(() => DisposeAfterStopAsync(process, stopped));
                if (!stopped.IsCompletedSuccessfully)
                    onTerminationPending?.Invoke(stopped);
            }
            throw;
        }
        finally
        {
            if (disposeOnReturn) process.Dispose();
        }
    }

    private static async Task CopyStdoutAsync(
        Process process, Stream destination, bool isolateProcessGroup, CancellationToken ct)
    {
        var pid = process.Id;
        try
        {
            await process.StandardOutput.BaseStream.CopyToAsync(destination, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Once the reader fails the child can block on a full pipe before
            // it exits, even while the parent is still writing its input.
            TryKill(process, pid, isolateProcessGroup);
            throw;
        }
    }

    /// <summary>
    /// Waits for exit and output EOF, but at most <paramref name="drain"/> after the
    /// main process has exited. False when that bound expired first.
    /// </summary>
    private static async Task<bool> WaitForOutputAsync(Process process, Task exited, TimeSpan drain, CancellationToken ct)
    {
        var complete = process.WaitForExitAsync(ct);
        if (await Task.WhenAny(complete, exited) == complete) { await complete; return true; }
        using var grace = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var bound = Task.Delay(drain, grace.Token);
        if (await Task.WhenAny(complete, bound) == complete)
        {
            grace.Cancel();
            await complete;
            return true;
        }
        ct.ThrowIfCancellationRequested();
        _ = complete.ContinueWith(task => _ = task.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return false;
    }

    internal static void IsolateLinuxProcessGroup(ProcessStartInfo start)
    {
        var setsid = File.Exists("/usr/bin/setsid") ? "/usr/bin/setsid"
            : File.Exists("/bin/setsid") ? "/bin/setsid"
            : throw new InvalidOperationException("Process-group isolation requires the Linux 'setsid' utility.");
        start.ArgumentList.Insert(0, start.FileName);
        start.FileName = setsid;
    }

    private static async Task StopAsync(Process process, int pid, bool isolatedProcessGroup, bool confirmGroupExit)
    {
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        process.Exited += (_, _) => exited.TrySetResult();
        process.EnableRaisingEvents = true;
        TryKill(process, pid, isolatedProcessGroup);
        if (!process.HasExited)
            await exited.Task;

        if (confirmGroupExit && isolatedProcessGroup && OperatingSystem.IsLinux())
        {
            while (!IsProcessGroupStopped(pid))
                await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
    }

    private static bool IsProcessGroupStopped(int group)
    {
        try { return !HasLiveGroupMember(group); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Keep the repository fenced while procfs cannot confirm exit.
            return false;
        }
    }

    private static bool HasLiveGroupMember(int group)
    {
        if (!ProcessSignalGuard.TrySignalProcessGroup(group, 0, "process-runner-group-check"))
            return false;

        // Orphaned zombies may stay in the group until reaped by the host.
        // They can no longer run Git or change refs.
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), out _)) continue;
            try
            {
                var stat = File.ReadAllText(Path.Combine(directory, "stat"));
                var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ', 4);
                if (fields.Length >= 3 && fields[0] is not ("Z" or "X")
                    && int.TryParse(fields[2], out var processGroup) && processGroup == group)
                    return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Process exited during enumeration or belongs to another user.
            }
        }
        return false;
    }

    private static async Task DisposeAfterStopAsync(Process process, Task stopped)
    {
        try { await stopped; }
        finally { process.Dispose(); }
    }

    private static void TryKill(Process process, int pid, bool isolatedProcessGroup)
    {
        if (isolatedProcessGroup && OperatingSystem.IsLinux())
        {
            try
            {
                // The group can outlive the leader and keep its pipes open.
                if (ProcessSignalGuard.TrySignalProcessGroup(pid, 9, "process-runner-group"))
                    return;
            }
            catch (InvalidOperationException)
            {
                // The runtime descendant-tree kill below remains available.
            }
        }
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch { /* best effort: the run is already being torn down */ }
    }
}

/// <summary>
/// Records the Bash job status at the process boundary before returning the
/// conventional 128+signal exit code to .NET. <see cref="Process.ExitCode"/>
/// alone cannot distinguish voluntary exit 137 from SIGKILL, while Bash's job
/// table retains that distinction from its own child wait.
/// </summary>
internal static class ProcessTermination
{
    internal const string BashWaitScript = """
        marker=$1
        shift
        trap 'LC_ALL=C jobs -l > "$marker"' CHLD
        "$@" <&0 &
        child=$!
        wait "$child"
        code=$?
        trap - CHLD
        job_status=$(< "$marker")
        : > "$marker"
        if (( code >= 129 && code <= 255 )) && [[ "$job_status" != *"Exit $code"* ]]; then
          printf '%s\n' "$((code - 128))" > "$marker"
        fi
        exit "$code"
        """;

    internal static SignalCapturingInvocation Wrap(
        string fileName,
        IReadOnlyList<string> arguments)
    {
        var statusPath = Path.Combine(
            Path.GetTempPath(),
            $"agent-runner-signal-{Environment.ProcessId}-{Guid.NewGuid():N}.status");
        var bash = File.Exists("/bin/bash") ? "/bin/bash"
            : File.Exists("/usr/bin/bash") ? "/usr/bin/bash"
            : throw new InvalidOperationException(
                "Agent CLI signal capture requires Bash on Linux.");
        return new SignalCapturingInvocation(
            bash,
            [
                "--noprofile",
                "--norc",
                "-c",
                BashWaitScript,
                "agent-runner-signal-wrapper",
                statusPath,
                fileName,
                .. arguments,
            ],
            statusPath);
    }

    internal static int? ReadRecordedSignal(string? statusPath, int exitCode)
    {
        if (statusPath is null || exitCode is < 129 or > 255) return null;
        try
        {
            return int.TryParse(File.ReadAllText(statusPath).Trim(), out var signal)
                   && signal is > 0 and < 128
                ? signal
                : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    internal static void DeleteStatusFile(string? statusPath)
    {
        if (statusPath is null) return;
        try { File.Delete(statusPath); }
        catch (IOException) { /* bounded best effort for an ephemeral status file */ }
        catch (UnauthorizedAccessException) { /* bounded best effort */ }
    }
}

internal sealed record SignalCapturingInvocation(
    string FileName,
    IReadOnlyList<string> Arguments,
    string StatusPath);

internal sealed class SignalRecordingCliSpawner(
    IReadOnlyList<string>? extraArguments = null,
    Action<ProcessStartInfo>? prepare = null,
    Action? started = null,
    Action<CodingAgentRunner.Model.RunStopReason>? stop = null)
    : CodingAgentRunner.Abstractions.ICliProcessSpawner, IDisposable
{
    private string? _statusPath;

    public CodingAgentRunner.Abstractions.CliSpawn Spawn(ProcessStartInfo startInfo)
    {
        AddArguments(startInfo.ArgumentList, extraArguments);
        var wrapped = ProcessTermination.Wrap(startInfo.FileName, startInfo.ArgumentList.ToArray());
        _statusPath = wrapped.StatusPath;
        startInfo.FileName = wrapped.FileName;
        startInfo.ArgumentList.Clear();
        foreach (var argument in wrapped.Arguments) startInfo.ArgumentList.Add(argument);
        prepare?.Invoke(startInfo);

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        process.Start();
        started?.Invoke();
        return new CodingAgentRunner.Abstractions.CliSpawn(
            process,
            startInfo.RedirectStandardInput ? process.StandardInput.BaseStream : Stream.Null,
            process.StandardOutput,
            process.StandardError,
            stop);
    }

    /// <summary>
    /// Adds caller options the CLI library has no field for (AGT-3971: the review
    /// aspect's shared system-prompt file). They go right after the print flag,
    /// ahead of any <c>--</c> separator, so the CLI reads them as options.
    /// </summary>
    internal static void AddArguments(IList<string> arguments, IReadOnlyList<string>? extra)
    {
        if (extra is null || extra.Count == 0) return;
        var at = arguments.IndexOf("-p");
        if (at < 0) at = arguments.IndexOf("--print");
        var separator = arguments.IndexOf("--");
        var insertAt = at >= 0 ? at + 1 : separator >= 0 ? separator : arguments.Count;
        for (var index = 0; index < extra.Count; index++)
            arguments.Insert(insertAt + index, extra[index]);
    }

    public int? ReadRecordedSignal(int exitCode)
        => ProcessTermination.ReadRecordedSignal(_statusPath, exitCode);

    public void Dispose() => ProcessTermination.DeleteStatusFile(_statusPath);
}

/// <summary>
/// Retains the tail of a child process stream under a hard character budget so a
/// long-running or runaway agent cannot grow the runner's heap without bound.
/// Oldest lines are evicted first; <see cref="ToString"/> prepends a one-line
/// elision notice when anything was dropped. At least the most recent line is
/// always kept, even if that single line exceeds the budget.
/// </summary>
internal sealed class BoundedOutputBuffer
{
    private readonly int _maxChars;
    private readonly Queue<string> _lines = new();
    private int _chars;
    private long _dropped;

    public BoundedOutputBuffer(int maxChars) => _maxChars = maxChars;

    public long DroppedLines => _dropped;

    public void Append(string line)
    {
        line ??= string.Empty;
        _lines.Enqueue(line);
        _chars += line.Length + 1; // account for the newline re-added on render
        while (_chars > _maxChars && _lines.Count > 1)
        {
            var evicted = _lines.Dequeue();
            _chars -= evicted.Length + 1;
            _dropped++;
        }
    }

    public override string ToString()
    {
        var sb = new System.Text.StringBuilder(_chars + 96);
        if (_dropped > 0)
            sb.Append("[runner] ").Append(_dropped)
              .Append(" earlier output line(s) elided to bound runner memory\n");
        foreach (var line in _lines) sb.Append(line).Append('\n');
        return sb.ToString();
    }
}
