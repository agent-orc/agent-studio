using AgentStudio.TaskServer.Contracts;
using AgentStudio.TaskServer.Contracts.RunnerWire;

namespace AgentRunner;

internal sealed record CodexReviewSandboxProbe(bool Ready, string Detail, string? NamespaceFailure = null)
{
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    public static Task<CodexReviewSandboxProbe> RunAsync(
        RunnerOptions options, CancellationToken ct, Action<string>? log = null)
        => ProbeAsync(options, false, ct, log);

    public static Task<CodexReviewSandboxProbe> WriteResultsAsync(
        RunnerOptions options, CancellationToken ct, Action<string>? log = null)
        => ProbeAsync(options, true, ct, log);

    private static async Task<CodexReviewSandboxProbe> ProbeAsync(
        RunnerOptions options, bool write, CancellationToken ct, Action<string>? log)
    {
        var platform = OperatingSystem.IsLinux() ? "linux"
            : OperatingSystem.IsMacOS() ? "macos"
            : OperatingSystem.IsWindows() ? "windows"
            : null;
        if (platform is null) return new(false, "No Codex sandbox probe is available for this platform.");

        DirectoryInfo? directory = null;
        var mode = write ? ChatArtifactSandbox.CodexWriteMode : "read-only";
        var operation = $"Codex {mode} sandbox probe";
        var marker = write ? "codex-results-write" : "codex-review-checkout-read";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            directory = Directory.CreateTempSubdirectory("codex-sandbox-");
            string[] prefix = ["-c", $"sandbox_mode=\"{mode}\"", "sandbox"];
            var help = await ProcessRunner.RunAsync(options.CodexCliBin, [.. prefix, "--help"],
                directory.FullName, ct: timeout.Token);
            if (!help.Success) return Failed("Codex sandbox help", help);

            // Legacy help lists the platform as a subcommand. Current Codex
            // selects the platform itself and treats a platform name as the command to run.
            if (help.StdOut.Split('\n').Any(line => line.StartsWith($"  {platform} ", StringComparison.Ordinal)))
                prefix = [.. prefix, platform];
            if (write)
            {
                // "sandbox" takes the mode as configuration, while "exec" takes --sandbox.
                var results = directory.CreateSubdirectory("results");
                string[] writer = platform == "windows"
                    ? ["cmd.exe", "/d", "/c", $"echo {marker}>probe.txt"]
                    : ["/bin/sh", "-c", $"echo {marker} > probe.txt"];
                var writeResult = await ProcessRunner.RunAsync(options.CodexCliBin,
                    [.. prefix, .. ChatArtifactSandbox.CodexWriteSettings, "--", .. writer], results.FullName, ct: timeout.Token);
                var file = Path.Combine(results.FullName, "probe.txt");
                if (!writeResult.Success)
                    return Failed(operation, writeResult, CodexReviewCheckoutFailure.ReadNamespaceError(writeResult.StdErr));
                return File.Exists(file) && (await File.ReadAllTextAsync(file, timeout.Token)).Trim() == marker
                    ? new(true, "The Codex workspace-write sandbox wrote the results file.")
                    : new(false, $"{operation} did not write the expected results file.");
            }

            string[] command = platform == "windows"
                ? ["cmd.exe", "/d", "/c", "type", "probe.txt"]
                : ["/bin/cat", "probe.txt"];
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "probe.txt"), marker, timeout.Token);
            var result = await ProcessRunner.RunAsync(options.CodexCliBin, [.. prefix, "--", .. command],
                directory.FullName, ct: timeout.Token);
            if (result.Success && result.StdOut.Trim() == marker)
                return new(true, "The Codex read-only sandbox read the probe file.");
            var namespaceFailure = result.Success ? null : CodexReviewCheckoutFailure.ReadNamespaceError(result.StdErr);
            return Failed(operation, result, namespaceFailure);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(false, $"{operation} timed out.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new(false, $"{operation} failed: {exception.Message}");
        }
        finally
        {
            try { directory?.Delete(recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                log?.Invoke($"{operation} cleanup failed: {exception.Message}");
            }
        }
    }

    private static CodexReviewSandboxProbe Failed(string operation, ProcessResult result, string? namespaceFailure = null)
    {
        var detail = namespaceFailure
            ?? (string.IsNullOrWhiteSpace(result.StdErr) ? result.StdOut.Trim() : result.StdErr.Trim());
        return new(false, $"{operation} exited {result.ExitCode}. {detail[..Math.Min(detail.Length, 400)]}",
            namespaceFailure);
    }
}

/// <summary>One daemon owns the probe schedule. Concurrent attempts can revoke the last pass.</summary>
internal sealed class CodexResultsWriteCheck(RunnerOptions options, Action<string> log)
{
    private CodexResultsWriteProbe? _proof;
    private DateTime? _modified;
    private long _checked;
    private CodexResultsWriteProbe? _reported;

    public CodexResultsWriteProbe? Current => Volatile.Read(ref _proof);

    public void Revoke(string detail) => Interlocked.Exchange(ref _proof, new(false, detail));

    public async Task RefreshIfDueAsync(TimeProvider clock, CancellationToken ct)
    {
        if (options.Role != "coding") return;
        var previous = Current;
        var modified = Modified();
        if (previous is null || modified != _modified || clock.GetElapsedTime(_checked) >= CodexReviewSandboxProbe.Interval)
        {
            var result = modified is null
                ? new CodexReviewSandboxProbe(false, "The runner could not find the Codex executable.")
                : await CodexReviewSandboxProbe.WriteResultsAsync(options, ct, log);
            _modified = modified;
            _checked = clock.GetTimestamp();
            // A live namespace denial during this check supersedes its observation.
            Interlocked.CompareExchange(ref _proof, new(result.Ready, result.Detail), previous);
        }
    }

    public bool Changed()
    {
        var current = Current;
        if (current is null || _reported == current) return false;
        _reported = current;
        log($"coding Codex results write ready={current.Ready}: {current.Detail}");
        return true;
    }

    private DateTime? Modified()
    {
        try
        {
            var binary = RunnerCapabilityProbe.ResolveExecutable(options.CodexCliBin);
            return binary is null ? null : File.GetLastWriteTimeUtc(binary);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
