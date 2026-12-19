using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace AgentStudio.Management;

internal static class ProviderSignInSshTransport
{
    internal static string FencedScript(string script, string operationId, string expectedGeneration)
    {
        static bool Safe(string value) => value.Length <= 128 &&
            value.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.' or ':');
        if (!Safe(operationId) || !Safe(expectedGeneration))
            throw new ArgumentException("Renewal fence identifiers are invalid.");
        return script.Replace("__OPERATION_ID__", operationId, StringComparison.Ordinal)
            .Replace("__EXPECTED_GENERATION__", expectedGeneration, StringComparison.Ordinal);
    }

    internal static (Task<TResult> Completion, Action Cancel) Start<TResult>(
        string sshTarget, Action<string> onOutput, CancellationToken cancellationToken,
        string script, string provider, string transportName, bool forwardMarkers,
        Func<int, bool, IReadOnlyList<string>, bool, TResult> createResult)
    {
        var process = new Process { StartInfo = BuildStartInfo(sshTarget) };
        if (!process.Start()) throw new InvalidOperationException("SSH could not be started.");

        var cleanupContext = $"{transportName}: bounded SSH process cleanup";
        var completion = RunAsync(process, onOutput, cancellationToken, script, provider, forwardMarkers,
            cleanupContext, createResult);
        return (completion, () => TryKill(process, cleanupContext));
    }

    internal static ProcessStartInfo BuildStartInfo(string sshTarget)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "ssh",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        startInfo.ArgumentList.Add("-o");
        startInfo.ArgumentList.Add("BatchMode=yes");
        startInfo.ArgumentList.Add("-o");
        startInfo.ArgumentList.Add("ConnectTimeout=10");
        startInfo.ArgumentList.Add("-T");
        startInfo.ArgumentList.Add(sshTarget);
        startInfo.ArgumentList.Add("bash");
        startInfo.ArgumentList.Add("-s");
        return startInfo;
    }

    private static async Task<TResult> RunAsync<TResult>(
        Process process,
        Action<string> onOutput,
        CancellationToken cancellationToken,
        string script,
        string provider,
        bool forwardMarkers,
        string cleanupContext,
        Func<int, bool, IReadOnlyList<string>, bool, TResult> createResult)
    {
        var verified = $"{provider}-login-status=verified";
        var installed = $"{provider}-login-status=installed-awaiting-runner";
        var unitPrefix = $"{provider}-probe-unit=";
        var safeMarkers = new ConcurrentBag<string>();
        using var registration = cancellationToken.Register(() => TryKill(process, cleanupContext));
        try
        {
            await process.StandardInput.WriteAsync(script.AsMemory(), cancellationToken);
            await process.StandardInput.FlushAsync(cancellationToken);
            process.StandardInput.Close();

            var stdout = PumpAsync(process.StandardOutput);
            var stderr = PumpAsync(process.StandardError);
            await process.WaitForExitAsync(cancellationToken);
            await Task.WhenAll(stdout, stderr);
            var markers = safeMarkers.ToArray();
            return createResult(
                process.ExitCode,
                markers.Contains(verified, StringComparer.Ordinal),
                markers.Where(line => line.StartsWith(unitPrefix, StringComparison.Ordinal))
                    .Select(line => line[unitPrefix.Length..])
                    .Where(unit => unit.Length > 0)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray(),
                markers.Contains(installed, StringComparer.Ordinal));
        }
        catch (OperationCanceledException)
        {
            TryKill(process, cleanupContext);
            throw;
        }
        finally
        {
            process.Dispose();
        }

        async Task PumpAsync(StreamReader reader)
        {
            while (await reader.ReadLineAsync(cancellationToken) is { } line)
            {
                if (line == verified || line == installed || line.StartsWith(unitPrefix, StringComparison.Ordinal))
                {
                    safeMarkers.Add(line);
                    if (!forwardMarkers) continue;
                }
                onOutput(line);
            }
        }
    }

    private static void TryKill(Process process, string cleanupContext)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception exception)
        {
            SilentCatch.Note(exception, cleanupContext);
        }
    }
}
