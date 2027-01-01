namespace AgentRunner;

/// <summary>Checks and restores an attempt-owned Git checkout after a read-only agy turn.</summary>
internal sealed class AgyReadOnlyCheckout(string directory)
{
    internal const string Violation = "read-only-violation";
    internal const string CheckUnavailable = "read-only-check-unavailable";

    private string? _head;
    private string? _headRef;
    private string? _status;

    internal async Task<bool> CaptureAsync(CancellationToken ct)
    {
        _status = await GitAsync(["status", "--porcelain=v1", "--untracked-files=all"], ct);
        // A dirty baseline cannot be safely restored with reset and clean.
        if (_status.Length != 0) return false;
        _head = await GitAsync(["rev-parse", "--verify", "HEAD"], ct);
        _headRef = await GitAsync(["rev-parse", "--symbolic-full-name", "HEAD"], ct);
        return true;
    }

    internal async Task<bool> VerifyAndRestoreAsync()
    {
        // Cancellation ends the CLI turn, but must not skip the checkout check.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        var head = await ProcessRunner.RunAsync("git", ["rev-parse", "--verify", "HEAD"], directory, ct: ct);
        var headRef = await ProcessRunner.RunAsync("git", ["rev-parse", "--symbolic-full-name", "HEAD"], directory, ct: ct);
        var status = await GitAsync(["status", "--porcelain=v1", "--untracked-files=all"], ct);
        var sameRef = headRef.Success && headRef.StdOut == _headRef;
        if (sameRef && head.Success && head.StdOut == _head && status == _status) return true;

        if (!sameRef)
            await GitAsync(["checkout", "--detach", "--force", _head!.Trim()], ct);
        else
            await GitAsync(["reset", "--hard", _head!.Trim()], ct);
        await GitAsync(["clean", "-ffd"], ct);
        if (await GitAsync(["status", "--porcelain=v1", "--untracked-files=all"], ct) != _status)
            throw new IOException("Git did not restore the clean checkout.");
        return false;
    }

    internal static async Task<ProcessResult> InitializeProbeAsync(string directory, CancellationToken ct)
    {
        var init = await ProcessRunner.InitializeGitRepositoryAsync(directory, ct);
        if (!init.Success) return init;
        return await ProcessRunner.RunAsync("git",
            ["-c", "user.name=Studio", "-c", "user.email=studio@localhost", "-c", "commit.gpgSign=false",
                "commit", "--allow-empty", "-qm", "Initialize model acceptance probe"],
            workingDirectory: directory, ct: ct);
    }

    private async Task<string> GitAsync(string[] arguments, CancellationToken ct)
    {
        var result = await ProcessRunner.RunAsync("git", arguments, directory, ct: ct);
        if (!result.Success)
            throw new IOException($"Git {arguments[0]} failed with exit code {result.ExitCode}.");
        return result.StdOut;
    }
}
