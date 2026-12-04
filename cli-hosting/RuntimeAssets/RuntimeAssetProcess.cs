using System.Diagnostics;
using System.Text;

namespace AgentStudio.CliHosting.RuntimeAssets;

public static class RuntimeAssetProcess
{
    public static async Task<byte[]> ReadAsync(ProcessStartInfo start, int capacity, CancellationToken ct)
    {
        start.UseShellExecute = false;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        using var process = Process.Start(start) ?? throw new IOException("Could not start the runtime asset check.");
        try
        {
            var output = ReadBoundedAsync(process.StandardOutput.BaseStream, capacity, deadline.Token);
            var errors = ReadBoundedAsync(process.StandardError.BaseStream, 64 * 1024, deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
            var bytes = await output;
            var diagnostic = Encoding.UTF8.GetString(await errors).Trim();
            if (process.ExitCode != 0) throw new IOException(
                diagnostic.Length == 0 ? $"Runtime asset check exited with code {process.ExitCode}." : diagnostic);
            return bytes;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException("Runtime asset check timed out.");
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, int capacity, CancellationToken ct)
    {
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        var tooLarge = false;
        while (await stream.ReadAsync(buffer, ct) is > 0 and var count)
        {
            if (output.Length + count > capacity) tooLarge = true;
            if (!tooLarge) output.Write(buffer, 0, count);
        }
        if (tooLarge) throw new IOException("Runtime asset check exceeded its output limit.");
        return output.ToArray();
    }
}
