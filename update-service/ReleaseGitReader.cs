using System.Diagnostics;

namespace AgentTaskboard.UpdateService;

internal static class ReleaseGitReader
{
    internal static async Task<(int ExitCode, string Ref, string Error)> FetchAsync(
        UpdateServiceOptions options, string refSpec, CancellationToken ct)
    {
        var script = options.ReleaseGitScript ?? Path.Combine(options.StableCheckoutDir, "scripts", "release", "release-git.sh");
        var startInfo = new ProcessStartInfo(options.BashPath)
        {
            WorkingDirectory = options.StableCheckoutDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in new[] { script, "fetch", options.StableCheckoutDir, options.ReleaseReadUrl, refSpec })
            startInfo.ArgumentList.Add(argument.Replace('\\', '/'));

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            using var process = Process.Start(startInfo)!;
            var stdout = process.StandardOutput.ReadToEndAsync(budget.Token);
            var stderr = process.StandardError.ReadToEndAsync(budget.Token);
            try
            {
                await process.WaitForExitAsync(budget.Token);
                return (process.ExitCode, (await stdout).Trim(), (await stderr).Trim());
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                ct.ThrowIfCancellationRequested();
                return (-1, "", "The Stable release source fetch timed out.");
            }
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            return (-1, "", $"The Stable release Git helper could not start: {exception.Message}");
        }
    }
}
