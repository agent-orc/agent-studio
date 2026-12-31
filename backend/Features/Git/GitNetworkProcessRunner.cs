using System.ComponentModel;
using System.Diagnostics;

namespace AgentStudio.Git;

internal enum GitProcessFailureKind
{
    None,
    TimedOut,
    Cancelled,
    StartFailure,
    ResourceExhaustion,
}

internal sealed record GitProcessResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    GitProcessFailureKind FailureKind)
{
    public bool Success => FailureKind == GitProcessFailureKind.None && ExitCode == 0;
}

/// <summary>
/// A git run whose standard output is kept as raw bytes, for output that is
/// framed by byte counts (<c>git cat-file --batch</c>). A decoded string would
/// shift every offset after the first non-ASCII character.
/// </summary>
internal sealed record GitBinaryProcessResult(
    int ExitCode,
    byte[] StandardOutput,
    bool OutputTruncated,
    string StandardError,
    GitProcessFailureKind FailureKind)
{
    public bool Success => FailureKind == GitProcessFailureKind.None && ExitCode == 0;
}

/// <summary>
/// Owns bounded backend Git child-process execution. Output pipes are drained
/// concurrently, and every timeout or cancellation terminates the full process
/// tree before returning. This prevents a DNS or remote stall from retaining
/// Git processes and their inherited pipe handles for the backend lifetime.
/// The timeout bounds the Git process, not the moment this process looks at it:
/// a command that ended by itself keeps its result when the backend sees the
/// exit only after the deadline, for example after a long collection (AGT-5706).
/// Git callers reach it only through <see cref="GitProcessBoundary"/>, which
/// adds the read-request guard, child registration and telemetry.
/// </summary>
internal static class GitNetworkProcessRunner
{
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TerminationDrainTimeout = TimeSpan.FromSeconds(3);

    internal static GitProcessResult Run(
        ProcessStartInfo startInfo,
        string? stdin = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default,
        Func<ProcessStartInfo, Process?>? startProcess = null)
    {
        var result = RunCore(
            startInfo, stdin, timeout, cancellationToken,
            process => StartDedicatedRead(process.StandardOutput), string.Empty, startProcess);
        return new GitProcessResult(result.ExitCode, result.Output, result.Error, result.FailureKind);
    }

    /// <summary>
    /// Like <see cref="Run"/>, but standard output is read as bytes and kept up
    /// to <paramref name="maxOutputBytes"/>. Output past the cap is drained and
    /// discarded, and the result says so.
    /// </summary>
    internal static GitBinaryProcessResult RunBinary(
        ProcessStartInfo startInfo,
        string? stdin,
        long maxOutputBytes,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var result = RunCore(
            startInfo, stdin, timeout, cancellationToken,
            process => StartDedicatedBinaryRead(process.StandardOutput.BaseStream, maxOutputBytes),
            (Bytes: Array.Empty<byte>(), Truncated: false));
        return new GitBinaryProcessResult(
            result.ExitCode, result.Output.Bytes, result.Output.Truncated, result.Error, result.FailureKind);
    }

    private static (int ExitCode, TOutput Output, string Error, GitProcessFailureKind FailureKind) RunCore<TOutput>(
        ProcessStartInfo startInfo,
        string? stdin,
        TimeSpan? timeout,
        CancellationToken cancellationToken,
        Func<Process, Task<TOutput>> startOutputRead,
        TOutput emptyOutput,
        Func<ProcessStartInfo, Process?>? startProcess = null)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        ApplyWindowsLongPathConfig(startInfo);
        HostGitProcessHardening.Apply(startInfo);
        var boundedTimeout = timeout ?? DefaultTimeout;
        if (boundedTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout), "Git process timeout must be positive.");
        (int, TOutput, string, GitProcessFailureKind) Failed(GitProcessFailureKind kind, string error)
            => (-1, emptyOutput, error, kind);
        if (cancellationToken.IsCancellationRequested)
            return Failed(GitProcessFailureKind.Cancelled, "git operation cancelled");

        Process? process = null;
        Task<TOutput>? stdout = null;
        Task<string>? stderr = null;
        Task? input = null;
        var elapsed = Stopwatch.StartNew();

        try
        {
            process = startProcess is null ? Process.Start(startInfo) : startProcess(startInfo);
            if (process is null)
                return Failed(GitProcessFailureKind.StartFailure, "git process did not start");

            // GitService is predominantly synchronous. Blocking that path on
            // RunAsync().GetResult() made process-exit and pipe continuations
            // compete with parallel xUnit/Kestrel work for ThreadPool threads.
            // Dedicated readers preserve concurrent pipe draining without any
            // ThreadPool continuation dependency in the synchronous boundary.
            // They come from GitPipeDrainThreads, which reuses idle threads
            // instead of starting two per child (AGT-3567).
            stdout = startOutputRead(process);
            stderr = StartDedicatedRead(process.StandardError);
            if (stdin is not null)
                input = StartDedicatedWrite(process.StandardInput, stdin);

            while (!process.WaitForExit(WaitSliceMilliseconds))
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    TerminateAndDrain(process, stdout, stderr, input);
                    return Failed(GitProcessFailureKind.Cancelled, "git operation cancelled");
                }
                if (elapsed.Elapsed >= boundedTimeout)
                {
                    // The slice above can end late in a paused process, before
                    // the runtime has read the child's exit: look once more.
                    if (process.WaitForExit(WaitSliceMilliseconds)) break;
                    TerminateAndDrain(process, stdout, stderr, input);
                    return Failed(
                        GitProcessFailureKind.TimedOut,
                        $"git operation timed out after {boundedTimeout.TotalSeconds:0.###} seconds");
                }
            }

            var drainBudget = OutputDrainBudget(boundedTimeout, elapsed.Elapsed);
            if (!WaitForIo([stdout, stderr, input], drainBudget, cancellationToken))
            {
                TerminateAndDrain(process, stdout, stderr, input);
                if (cancellationToken.IsCancellationRequested)
                    return Failed(GitProcessFailureKind.Cancelled, "git operation cancelled");
                return Failed(
                    GitProcessFailureKind.TimedOut,
                    $"git operation timed out after {boundedTimeout.TotalSeconds:0.###} seconds");
            }

            return (
                process.ExitCode,
                stdout.GetAwaiter().GetResult(),
                stderr.GetAwaiter().GetResult(),
                GitProcessFailureKind.None);
        }
        catch (Exception ex)
        {
            TerminateAndDrain(process, stdout, stderr, input);
            var exhausted = IsResourceExhaustion(ex);
            return Failed(
                exhausted ? GitProcessFailureKind.ResourceExhaustion : GitProcessFailureKind.StartFailure,
                exhausted
                    ? $"git process resource exhaustion: {ex.Message}"
                    : $"git process failed: {ex.Message}");
        }
        finally
        {
            process?.Dispose();
        }
    }

    internal static async Task<GitProcessResult> RunAsync(
        ProcessStartInfo startInfo,
        string? stdin,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        Func<ProcessStartInfo, Process?>? startProcess = null,
        bool lowPriority = false)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        ApplyWindowsLongPathConfig(startInfo);
        HostGitProcessHardening.Apply(startInfo);
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout), "Git process timeout must be positive.");
        if (cancellationToken.IsCancellationRequested)
            return Failed(GitProcessFailureKind.Cancelled, "git operation cancelled");

        Process? process = null;
        Task<string>? stdout = null;
        Task<string>? stderr = null;
        var inputSent = stdin is null;
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(timeout);
        // The deadline must not drop the output of a child that has ended.
        using var reads = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        try
        {
            process = startProcess is null
                ? Process.Start(lowPriority ? WithLowPriority(startInfo) : startInfo)
                : startProcess(startInfo);
            if (process is null)
                return Failed(GitProcessFailureKind.StartFailure, "git process did not start");

            stdout = process.StandardOutput.ReadToEndAsync(reads.Token);
            stderr = process.StandardError.ReadToEndAsync(reads.Token);

            if (stdin is not null)
            {
                await process.StandardInput.WriteAsync(stdin.AsMemory(), bounded.Token).ConfigureAwait(false);
                process.StandardInput.Close();
                inputSent = true;
            }

            await process.WaitForExitAsync(bounded.Token).ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).WaitAsync(bounded.Token).ConfigureAwait(false);
            return new GitProcessResult(
                process.ExitCode,
                stdout.Result,
                stderr.Result,
                GitProcessFailureKind.None);
        }
        catch (OperationCanceledException)
        {
            if (inputSent && !cancellationToken.IsCancellationRequested
                && await EndedByItselfAsync(process, stdout, stderr).ConfigureAwait(false))
            {
                return new GitProcessResult(
                    process!.ExitCode,
                    stdout!.Result,
                    stderr!.Result,
                    GitProcessFailureKind.None);
            }
            var cancelled = cancellationToken.IsCancellationRequested;
            await reads.CancelAsync().ConfigureAwait(false);
            await TerminateAndDrainAsync(process, stdout, stderr).ConfigureAwait(false);
            return Failed(
                cancelled ? GitProcessFailureKind.Cancelled : GitProcessFailureKind.TimedOut,
                cancelled
                    ? "git operation cancelled"
                    : $"git operation timed out after {timeout.TotalSeconds:0.###} seconds");
        }
        catch (Exception ex)
        {
            await reads.CancelAsync().ConfigureAwait(false);
            await TerminateAndDrainAsync(process, stdout, stderr).ConfigureAwait(false);
            var exhausted = IsResourceExhaustion(ex);
            return Failed(
                exhausted ? GitProcessFailureKind.ResourceExhaustion : GitProcessFailureKind.StartFailure,
                exhausted
                    ? $"git process resource exhaustion: {ex.Message}"
                    : $"git process failed: {ex.Message}");
        }
        finally
        {
            process?.Dispose();
        }
    }

    /// <summary>
    /// How long the output of a child that has ended may still take: the rest of
    /// the timeout, and at least the time a termination gets. The output is
    /// complete by then unless a process the child left behind holds the pipes.
    /// </summary>
    internal static TimeSpan OutputDrainBudget(TimeSpan timeout, TimeSpan elapsed)
    {
        var remaining = timeout - elapsed;
        return remaining > TerminationDrainTimeout ? remaining : TerminationDrainTimeout;
    }

    /// <summary>
    /// True when the child had ended when the deadline passed and its output is
    /// complete. Bounded by one wait slice and the drain time of a termination.
    /// </summary>
    private static async Task<bool> EndedByItselfAsync(Process? process, Task<string>? stdout, Task<string>? stderr)
    {
        if (process is null || stdout is null || stderr is null
            || !process.WaitForExit(WaitSliceMilliseconds))
            return false;
        try
        {
            await Task.WhenAll(stdout, stderr).WaitAsync(TerminationDrainTimeout).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "GitNetworkProcessRunner: output of an ended child after the deadline");
            return false;
        }
    }

    private static ProcessStartInfo WithLowPriority(ProcessStartInfo git)
    {
        var nice = NiceExecutable;
        if (nice is null) return git;
        var start = new ProcessStartInfo(nice)
        {
            WorkingDirectory = git.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = git.RedirectStandardInput,
            RedirectStandardOutput = git.RedirectStandardOutput,
            RedirectStandardError = git.RedirectStandardError,
        };
        start.Environment.Clear();
        foreach (var (key, value) in git.Environment) start.Environment[key] = value;
        foreach (var arg in new[] { "-n", "19", git.FileName }) start.ArgumentList.Add(arg);
        foreach (var arg in git.ArgumentList) start.ArgumentList.Add(arg);
        return start;
    }

    private static readonly string? NiceExecutable = OperatingSystem.IsWindows() ? null
        : (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Where(Path.IsPathFullyQualified)
            .Prepend("/bin").Prepend("/usr/bin")
            .Select(directory => Path.Combine(directory, "nice"))
            .FirstOrDefault(File.Exists);

    /// <summary>
    /// Every backend git spawn on Windows runs with <c>core.longpaths=true</c>
    /// (injected as command-line config via the <c>GIT_CONFIG_*</c> environment,
    /// appended after any pairs the caller already set). Without it, Git for
    /// Windows enforces MAX_PATH on every file it touches, and the runner's
    /// long refs break real operations: fetching a collision branch
    /// (<c>runner/&lt;host&gt;/&lt;key&gt;-collision-&lt;sha&gt;-&lt;sha&gt;</c>)
    /// into <c>refs/remotes/origin/...</c> of an ordinary checkout dies with
    /// "cannot lock ref ... Filename too long", and even reading such a ref back
    /// fails - which turned a provably delivered AGT-2494 salvage into an
    /// escalated "unverified delivery". The refs the flag lets git write are
    /// long-path files that non-long-path tools on the same checkout may not
    /// handle, which is the lesser evil against delivery verification failing
    /// outright; retention prunes those refs. No-op off Windows.
    /// </summary>
    private static void ApplyWindowsLongPathConfig(ProcessStartInfo startInfo)
    {
        if (!OperatingSystem.IsWindows()) return;

        var count = 0;
        if (startInfo.Environment.TryGetValue("GIT_CONFIG_COUNT", out var existing)
            && int.TryParse(existing, out var parsed)
            && parsed > 0)
        {
            count = parsed;
        }

        startInfo.Environment[$"GIT_CONFIG_KEY_{count}"] = "core.longpaths";
        startInfo.Environment[$"GIT_CONFIG_VALUE_{count}"] = "true";
        startInfo.Environment["GIT_CONFIG_COUNT"] =
            (count + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static GitProcessResult Failed(GitProcessFailureKind kind, string error)
        => new(-1, string.Empty, error, kind);

    private const int WaitSliceMilliseconds = 25;

    private static Task<string> StartDedicatedRead(StreamReader reader)
        => GitPipeDrainThreads.Run(reader.ReadToEnd);

    private static Task<(byte[] Bytes, bool Truncated)> StartDedicatedBinaryRead(
        Stream stream,
        long maxBytes)
        => GitPipeDrainThreads.Run(
            () =>
            {
                using var kept = new MemoryStream();
                var buffer = new byte[81_920];
                var truncated = false;
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    var room = (int)Math.Max(0, Math.Min(read, maxBytes - kept.Length));
                    if (room > 0) kept.Write(buffer, 0, room);
                    if (room < read) truncated = true;
                }
                return (kept.ToArray(), truncated);
            });

    private static Task StartDedicatedWrite(StreamWriter writer, string value)
        => GitPipeDrainThreads.Run(
            () =>
            {
                writer.Write(value);
                writer.Close();
            });

    private static bool WaitForIo(
        IEnumerable<Task?> tasks,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var pending = tasks.OfType<Task>().ToArray();
        if (pending.Length == 0) return true;

        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < timeout)
        {
            if (cancellationToken.IsCancellationRequested) return false;
            var remainingMilliseconds = Math.Max(
                1,
                (int)Math.Ceiling(Math.Min(
                    WaitSliceMilliseconds,
                    (timeout - elapsed.Elapsed).TotalMilliseconds)));
            if (Task.WaitAll(pending, remainingMilliseconds)) return true;
        }
        return false;
    }

    private static void TerminateAndDrain(
        Process? process,
        Task? stdout,
        Task<string>? stderr,
        Task? input)
    {
        if (process is null) return;

        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "GitNetworkProcessRunner: synchronous process-tree termination");
        }

        try
        {
            process.WaitForExit((int)TerminationDrainTimeout.TotalMilliseconds);
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "GitNetworkProcessRunner: synchronous exit wait");
        }

        try
        {
            WaitForIo([stdout, stderr, input], TerminationDrainTimeout);
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "GitNetworkProcessRunner: bounded synchronous post-termination drain");
        }
    }

    private static async Task TerminateAndDrainAsync(
        Process? process,
        Task<string>? stdout,
        Task<string>? stderr)
    {
        if (process is null) return;

        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "GitNetworkProcessRunner: process-tree termination");
        }

        var drains = new List<Task>(3);
        try { drains.Add(process.WaitForExitAsync(CancellationToken.None)); }
        catch (Exception ex) { SilentCatch.Note(ex, "GitNetworkProcessRunner: exit wait setup"); }
        if (stdout is not null) drains.Add(stdout);
        if (stderr is not null) drains.Add(stderr);
        if (drains.Count == 0) return;

        try
        {
            await Task.WhenAll(drains)
                .WaitAsync(TerminationDrainTimeout)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            SilentCatch.Note(ex, "GitNetworkProcessRunner: bounded post-termination drain");
        }
    }

    private static bool IsResourceExhaustion(Exception exception)
    {
        if (exception is OutOfMemoryException) return true;
        if (exception is Win32Exception win32
            && win32.NativeErrorCode is 4 or 8 or 14 or 18 or 23 or 24)
            return true;

        var message = exception.Message;
        return message.Contains("too many open files", StringComparison.OrdinalIgnoreCase)
            || message.Contains("not enough memory", StringComparison.OrdinalIgnoreCase)
            || message.Contains("resource temporarily unavailable", StringComparison.OrdinalIgnoreCase)
            || message.Contains("insufficient system resources", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Process-local Git settings for repository content handled by the Studio host.</summary>
internal static class HostGitProcessHardening
{
    /// <summary>
    /// Appended last to every host Git process. <c>core.symlinks=false</c>
    /// makes a checkout write a committed link as a plain file holding the
    /// link text, so no later reader of the checkout follows it.
    /// </summary>
    internal static readonly IReadOnlyList<(string Key, string Value)> Settings =
    [
        ("core.hooksPath", OperatingSystem.IsWindows() ? "NUL" : "/dev/null"),
        ("core.fsmonitor", "false"),
        ("core.symlinks", "false"),
        ("safe.bareRepository", "explicit"),
        ("maintenance.auto", "false"),
        ("gc.auto", "0"),
    ];

    internal static void Apply(ProcessStartInfo startInfo)
    {
        SelectBareRepository(startInfo);
        // Before the hardening keys: the check below expects those last.
        GitHubAppGitRouting.Apply(startInfo);
        var count = startInfo.Environment.TryGetValue("GIT_CONFIG_COUNT", out var raw)
            && int.TryParse(raw, out var previous) && previous >= 0 ? previous : 0;
        if (EndsWithSettings(startInfo, count)) return;

        foreach (var (key, value) in Settings)
        {
            startInfo.Environment[$"GIT_CONFIG_KEY_{count}"] = key;
            startInfo.Environment[$"GIT_CONFIG_VALUE_{count}"] = value;
            count++;
        }
        startInfo.Environment["GIT_CONFIG_COUNT"] = count.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static bool EndsWithSettings(ProcessStartInfo startInfo, int count)
    {
        var first = count - Settings.Count;
        if (first < 0) return false;
        for (var index = 0; index < Settings.Count; index++)
        {
            var (key, value) = Settings[index];
            if (!startInfo.Environment.TryGetValue($"GIT_CONFIG_KEY_{first + index}", out var actualKey)
                || actualKey != key
                || !startInfo.Environment.TryGetValue($"GIT_CONFIG_VALUE_{first + index}", out var actualValue)
                || actualValue != value)
                return false;
        }
        return true;
    }

    private static void SelectBareRepository(ProcessStartInfo startInfo)
    {
        var args = startInfo.ArgumentList;
        if (args.Any(arg => arg == "--git-dir" || arg.StartsWith("--git-dir=", StringComparison.Ordinal)))
            return;

        var directory = string.IsNullOrWhiteSpace(startInfo.WorkingDirectory)
            ? Environment.CurrentDirectory : Path.GetFullPath(startInfo.WorkingDirectory);
        for (var index = 0; index + 1 < args.Count; index++)
        {
            if (args[index] != "-C") continue;
            directory = Path.GetFullPath(args[++index], directory);
        }
        if (IsBareRepository(directory)) args.Insert(0, "--git-dir=" + directory);
    }

    internal static bool IsBareRepository(string directory)
        => Directory.Exists(directory)
           && File.Exists(Path.Combine(directory, "HEAD"))
           && Directory.Exists(Path.Combine(directory, "objects"))
           && Directory.Exists(Path.Combine(directory, "refs"))
           && !Directory.Exists(Path.Combine(directory, ".git"))
           && !File.Exists(Path.Combine(directory, ".git"));
}
