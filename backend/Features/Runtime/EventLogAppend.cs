namespace AgentStudio.Runtime;

/// <summary>Appends one newline-terminated bus or runtime record under the writer's file lock.</summary>
internal static class EventLogAppend
{
    internal static async Task WriteAsync(string path, ReadOnlyMemory<byte> record, SemaphoreSlim gate, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var stream = new FileStream(
                path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read,
                bufferSize: 4096, useAsync: true);
            // A crash can leave a partial row or a complete row without its delimiter.
            // Keep the original bytes and start the next record on a fresh line.
            if (stream.Length > 0)
            {
                stream.Seek(-1, SeekOrigin.End);
                if (stream.ReadByte() != '\n') stream.WriteByte((byte)'\n');
            }
            await stream.WriteAsync(record, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }
}
