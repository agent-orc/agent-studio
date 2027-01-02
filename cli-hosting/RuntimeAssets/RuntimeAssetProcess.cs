using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace AgentStudio.CliHosting.RuntimeAssets;

public static class RuntimeAssetProcess
{
    private const int TextFileBusy = 26;
    private static readonly TimeSpan BusyRetryDelay = TimeSpan.FromMilliseconds(50);

    /// <param name="busyWait">How long to retry on Linux while the program file is still open for
    /// writing (ETXTBSY). A concurrent fork can briefly inherit the writer of a file this process
    /// has just written. Every other start error is reported at once.</param>
    public static async Task<byte[]> ReadAsync(ProcessStartInfo start, int capacity, CancellationToken ct,
        TimeSpan busyWait = default)
    {
        start.UseShellExecute = false;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        using var process = await StartAsync(start, busyWait, ct);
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

    private static async Task<Process> StartAsync(ProcessStartInfo start, TimeSpan busyWait, CancellationToken ct)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return Process.Start(start) ?? throw new IOException("Could not start the runtime asset check.");
            }
            catch (Win32Exception ex) when (OperatingSystem.IsLinux() && ex.NativeErrorCode == TextFileBusy
                && waited.Elapsed + BusyRetryDelay <= busyWait)
            {
                await Task.Delay(BusyRetryDelay, ct);
            }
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
