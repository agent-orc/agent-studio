namespace AgentRunner;

internal sealed record CodexReviewSandboxProbe(bool Ready, string Detail, string? NamespaceFailure = null)
{
    public static async Task<CodexReviewSandboxProbe> RunAsync(
        RunnerOptions options, CancellationToken ct, Action<string>? log = null)
    {
        var platform = OperatingSystem.IsLinux() ? "linux"
            : OperatingSystem.IsMacOS() ? "macos"
            : OperatingSystem.IsWindows() ? "windows"
            : null;
        if (platform is null) return new(false, "No Codex sandbox probe is available for this platform.");

        DirectoryInfo? directory = null;
        const string marker = "codex-review-checkout-read";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            directory = Directory.CreateTempSubdirectory("codex-review-sandbox-");
            string[] prefix = ["-c", "sandbox_mode=\"read-only\"", "sandbox"];
            var help = await ProcessRunner.RunAsync(options.CodexCliBin, [.. prefix, "--help"],
                directory.FullName, ct: timeout.Token);
            if (!help.Success) return Failed("Codex sandbox help", help);

            // Legacy help lists the platform as a subcommand. Current Codex
            // selects the platform itself and treats a platform name as the command to run.
            if (help.StdOut.Split('\n').Any(line => line.StartsWith($"  {platform} ", StringComparison.Ordinal)))
                prefix = [.. prefix, platform];
            string[] command = platform == "windows"
                ? ["cmd.exe", "/d", "/c", "type", "probe.txt"]
                : ["/bin/cat", "probe.txt"];
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "probe.txt"), marker, timeout.Token);
            var result = await ProcessRunner.RunAsync(options.CodexCliBin, [.. prefix, "--", .. command],
                directory.FullName, ct: timeout.Token);
            if (result.Success && result.StdOut.Trim() == marker)
                return new(true, "The Codex read-only sandbox read the probe file.");
            var namespaceFailure = result.Success ? null : CodexReviewCheckoutFailure.ReadNamespaceError(result.StdErr);
            return Failed("Codex read-only sandbox probe", result, namespaceFailure);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(false, "Codex read-only sandbox probe timed out.");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new(false, $"Codex read-only sandbox probe failed: {exception.Message}");
        }
        finally
        {
            try { directory?.Delete(recursive: true); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                log?.Invoke($"Codex read-only sandbox probe cleanup failed: {exception.Message}");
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
