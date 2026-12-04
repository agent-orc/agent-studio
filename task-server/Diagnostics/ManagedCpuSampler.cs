using System.Diagnostics.Tracing;
using System.Text;
using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.EventPipe;

namespace AgentStudio.TaskServer.Diagnostics;

/// <summary>Collects managed-mode EventPipe samples from the current process.</summary>
public sealed class ManagedCpuSampler(ILogger<ManagedCpuSampler> logger)
{
    public const int DurationSeconds = 10;
    private const int MaxTraceBytes = 32 * 1024 * 1024;
    private int _active;

    public async Task<IResult> SampleAsync(Func<Task> audit, CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref _active, 1, 0) != 0)
            return Results.Conflict(new { error = "cpu-sample-in-progress" });

        try
        {
            await audit();
            return Results.Text(await CaptureAsync(ct), "text/plain");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Managed CPU sample failed after admission.");
            return Results.Problem("The managed CPU sample could not be collected.", statusCode: 503);
        }
        finally
        {
            Volatile.Write(ref _active, 0);
        }
    }

    private static async Task<string> CaptureAsync(CancellationToken ct)
    {
        var directory = Directory.CreateTempSubdirectory("studio-cpu-");
        try
        {
            var path = Path.Combine(directory.FullName, "cpu.nettrace");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(DurationSeconds + 15));
            var token = timeout.Token;
            var client = new DiagnosticsClient(Environment.ProcessId);
            await using (var file = File.Create(path))
            using (var session = await client.StartEventPipeSessionAsync(
                       new EventPipeProvider(SampleProfilerTraceEventParser.ProviderName, EventLevel.Informational),
                       requestRundown: true, circularBufferMB: 8, token: token))
            {
                var drain = CopyTraceAsync(session.EventStream, file, token);
                using var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
                var duration = Task.Delay(TimeSpan.FromSeconds(DurationSeconds), delayCancellation.Token);
                await Task.WhenAny(drain, duration);
                await delayCancellation.CancelAsync();
                try
                {
                    // Stop even if the request was cancelled or the trace exceeded the byte limit.
                    using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await session.StopAsync(stopTimeout.Token);
                }
                finally
                {
                    await drain;
                }
            }

            ct.ThrowIfCancellationRequested();
            return Summarize(path, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task CopyTraceAsync(Stream input, Stream output, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        var total = 0;
        while (await input.ReadAsync(buffer, ct) is var length && length > 0)
        {
            total += length;
            if (total > MaxTraceBytes)
                throw new InvalidDataException("The CPU trace exceeded the capture size limit.");
            await output.WriteAsync(buffer.AsMemory(0, length), ct);
        }
    }

    private static string Summarize(string path, CancellationToken ct)
    {
        using var trace = new TraceLog(TraceLog.CreateFromEventPipeDataFile(path));
        using var events = trace.Events.GetSource();
        var counts = new Dictionary<CallStackIndex, int>();
        var missingStacks = 0;
        new SampleProfilerTraceEventParser(events).ThreadSample += sample =>
        {
            ct.ThrowIfCancellationRequested();
            if (sample.Type != ClrThreadSampleType.Managed) return;
            var stack = sample.CallStackIndex();
            if (stack == CallStackIndex.Invalid)
                missingStacks++;
            else
                counts[stack] = counts.GetValueOrDefault(stack) + 1;
        };
        events.Process();

        var stacks = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (index, count) in counts)
        {
            ct.ThrowIfCancellationRequested();
            var frames = new List<string>();
            for (var stack = trace.CallStacks[index]; stack is not null && frames.Count < 32; stack = stack.Caller)
            {
                var name = stack.CodeAddress.Method?.FullMethodName;
                if (name is not null) frames.Add(name.Length <= 256 ? name : name[..256]);
            }
            if (frames.Count == 0)
            {
                missingStacks += count;
                continue;
            }
            var key = string.Join("\n  ", frames);
            stacks[key] = stacks.GetValueOrDefault(key) + count;
        }

        var output = new StringBuilder()
            .AppendLine($"Managed-mode runtime samples over {DurationSeconds} seconds (leaf first)")
            .AppendLine($"Samples with named stacks: {stacks.Values.Sum()}. Samples without named stacks: {missingStacks}.");
        foreach (var (stack, count) in stacks.OrderByDescending(row => row.Value).ThenBy(row => row.Key, StringComparer.Ordinal).Take(20))
            output.AppendLine().AppendLine($"{count} samples").Append("  ").AppendLine(stack);
        return output.ToString();
    }
}
