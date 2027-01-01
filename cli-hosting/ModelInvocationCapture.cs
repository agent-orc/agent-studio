using System.Text;
using System.Text.Json;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.CliHosting;

/// <summary>Checkpoints safe evidence as it arrives, then seals the invocation before delivery.</summary>
public sealed class ModelInvocationCapture(string cli, Action<ModelInvocationUsage, bool> save,
    string receiptGranularity = "turn") : IDisposable
{
    private readonly ModelUsageCapture capture = new(cli);
    private readonly object gate = new();
    private long? startedAt;
    private bool closed;
    private bool observed;

    public void Started()
    {
        lock (gate)
        {
            if (closed || startedAt is not null) return;
            startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Save("interrupted", false);
        }
    }

    public void Observe(string line)
    {
        if (cli is "claude" or "codex") Observe(Encoding.UTF8.GetBytes(line));
    }

    public void ObserveSingleResponse(JsonElement response)
    {
        lock (gate)
        {
            if (closed || startedAt is not { } requestedAt ||
                ModelUsageCapture.ReadSingleResponse(cli, response, requestedAt) is not { } usage ||
                !capture.AddResponse(usage)) return;
            observed = true;
            Save("interrupted", false);
        }
    }

    public Task<string> ReadOutputAsync(StreamReader reader, CancellationToken ct, bool document = false,
        Action<string>? onLine = null)
        => ReadLinesAsync(reader, line => { Observe(line); onLine?.Invoke(line); }, ct,
            document ? Observe : null);

    /// <summary>
    /// Read a CLI's stdout to the end and hand each complete line to
    /// <paramref name="onLine"/> as it arrives. A final unterminated line is
    /// handed over too, unless <paramref name="onDocument"/> takes the whole
    /// output instead.
    /// </summary>
    public static async Task<string> ReadLinesAsync(StreamReader reader, Action<string> onLine,
        CancellationToken ct, Action<string>? onDocument = null)
    {
        var output = new StringBuilder();
        var buffer = new char[4096];
        var lineStart = 0;
        var consumed = 0;
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), ct)) != 0)
        {
            output.Append(buffer, 0, count);
            for (var index = 0; index < count; index++)
            {
                if (buffer[index] != '\n') continue;
                var end = consumed + index;
                onLine(output.ToString(lineStart, end - lineStart));
                lineStart = end + 1;
            }
            consumed += count;
        }
        var result = output.ToString();
        if (onDocument is not null) onDocument(result);
        else if (lineStart != consumed) onLine(result[lineStart..]);
        return result;
    }

    public void Observe(ReadOnlyMemory<byte> line)
    {
        lock (gate)
        {
            if (closed || !capture.ReadLine(line)) return;
            observed = true;
            Save("interrupted", false);
        }
    }

    public void Finish(string outcome)
    {
        lock (gate)
        {
            if (closed) return;
            closed = true;
            if (startedAt is not null || observed) Save(outcome, true);
        }
    }

    private void Save(string outcome, bool ready)
    {
        var (receipt, responses) = capture.Snapshot();
        save(new(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), outcome, startedAt is not null || observed,
            receipt, responses, receiptGranularity, capture.Truncated), ready);
    }

    public void Dispose() => Finish("interrupted");
}
