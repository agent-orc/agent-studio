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
    internal AgentStudio.TaskServer.Contracts.ReviewTestRunEvidenceDto? ReviewTestRun { get; init; }
    internal string? ReviewTestReportPath { get; init; }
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
        Stream? stdoutDestination = null)
    {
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

        using var process = new Process { StartInfo = psi };
        // Each stream's DataReceived events are serialised by the runtime and the
        // two buffers are independent, so no locking is needed; WaitForExit() below
        // drains both readers before the result is materialised.
        var outBuf = new BoundedOutputBuffer(StdOutBudgetChars);
        var errBuf = new BoundedOutputBuffer(StdErrBudgetChars);

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            outBuf.Append(e.Data);
            onStdOut?.Invoke(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            errBuf.Append(e.Data);
            onStdErr?.Invoke(e.Data);
        };

        if (!process.Start())
            throw new InvalidOperationException($"Failed to start process '{fileName}'.");

        Task? copyStdout = null;
        if (stdoutDestination is null)
            process.BeginOutputReadLine();
        else
            copyStdout = process.StandardOutput.BaseStream.CopyToAsync(stdoutDestination, ct);
        process.BeginErrorReadLine();
        // Handed out before the first await so a caller-owned watchdog can watch
        // the whole tree from the moment it exists.
        onStarted?.Invoke(process.Id);

        if (stdin != null)
        {
            try
            {
            await process.StandardInput.WriteAsync(stdin);
            }
            catch (IOException)
            {
                // A child may close stdin as it exits after already producing a
                // terminal response. Preserve its captured output and exit code
                // instead of replacing that truthful result with a pipe error.
            }
            finally
            {
                try { process.StandardInput.Close(); }
                catch (IOException) { /* the child already closed its pipe */ }
            }
        }

        try
        {
            await process.WaitForExitAsync(ct);
            if (copyStdout is not null) await copyStdout;
        }
        catch (OperationCanceledException)
        {
            TryKill(process, isolateProcessGroup);
            if (copyStdout is not null) await copyStdout;
            throw;
        }

        // WaitForExitAsync returns before the async readers have flushed the
        // last buffered lines. The synchronous wait drains both readers.
        process.WaitForExit();
        return new ProcessResult(process.ExitCode, outBuf.ToString(), errBuf.ToString());
    }

    internal static void IsolateLinuxProcessGroup(ProcessStartInfo start)
    {
        var setsid = File.Exists("/usr/bin/setsid") ? "/usr/bin/setsid"
            : File.Exists("/bin/setsid") ? "/bin/setsid"
            : throw new InvalidOperationException("Process-group isolation requires the Linux 'setsid' utility.");
        start.ArgumentList.Insert(0, start.FileName);
        start.FileName = setsid;
    }

    private static void TryKill(Process process, bool isolatedProcessGroup)
    {
        if (isolatedProcessGroup && OperatingSystem.IsLinux())
        {
            try
            {
                if (!process.HasExited)
                    ProcessSignalGuard.TrySignalProcessGroup(process.Id, 9, "process-runner-group");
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
