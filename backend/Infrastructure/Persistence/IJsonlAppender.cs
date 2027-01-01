using System.Text;
using System.Text.Json;

namespace AgentStudio.Infrastructure.Persistence;

/// <summary>
/// Single point of code for "append one line to a JSONL file" — the
/// pattern that previously lived inline in 20+ services. Holds a
/// per-path <see cref="SemaphoreSlim"/> so concurrent appenders cannot
/// interleave bytes; guarantees newline termination; ensures parent
/// directories exist; serializes via shared JSON options so every JSONL
/// file in the workspace uses the same casing and null-handling rules.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why.</b> Before this helper existed, 22 backend services rolled
/// their own <c>new FileStream(path, FileMode.Append, ...)</c> blocks;
/// only 4 wrapped the write in a semaphore. The other 18 are at risk
/// of byte-interleaving when two threads append simultaneously — the
/// .NET docs only guarantee atomicity for a single &lt;4 KB write under
/// <see cref="FileMode.Append"/> on NTFS, and many of our writes
/// exceed that (token-usage records, observation payloads).
/// </para>
/// <para>
/// <b>Best-effort contract.</b> All append methods throw on IO failure
/// so the caller can decide between log-and-continue (the bus / runtime
/// log path) and propagate (test fixtures). The caller chooses.
/// </para>
/// </remarks>
public interface IJsonlAppender
{
    /// <summary>Serialise <paramref name="record"/> as a single JSONL line
    /// and append it to <paramref name="path"/>. Newlines inside the JSON
    /// representation are flattened to single spaces so each on-disk line
    /// stays parseable on its own.</summary>
    Task AppendAsync<T>(string path, T record, JsonSerializerOptions? options = null, CancellationToken ct = default);

    /// <summary>Append a pre-formatted line. The helper adds the trailing
    /// newline if missing and flattens any embedded newlines. Use when the
    /// caller has already serialised (e.g. legacy paths writing pre-built
    /// strings).</summary>
    Task AppendLineAsync(string path, string line, CancellationToken ct = default);
}

/// <summary>
/// Appender instances share a bounded set of gates so requests targeting
/// the same file cannot both write at the same end offset.
/// </summary>
public sealed class JsonlAppender : IJsonlAppender
{
    private static readonly JsonSerializerOptions DefaultOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly SemaphoreSlim[] WriteGates = Enumerable.Range(0, 256)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task AppendAsync<T>(string path, T record, JsonSerializerOptions? options = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var json = JsonSerializer.Serialize(record, options ?? DefaultOptions);
        await AppendLineAsync(path, json, ct).ConfigureAwait(false);
    }

    public async Task AppendLineAsync(string path, string line, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(line);

        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var hash = StringComparer.OrdinalIgnoreCase.GetHashCode(path);
        var sem = WriteGates[(uint)hash % WriteGates.Length];
        await sem.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await AppendRecordAsync(path, line, ct).ConfigureAwait(false);
        }
        finally
        {
            sem.Release();
        }
    }

    // The caller holds the file gate through the tail check, write and flush.
    internal static async Task AppendRecordAsync(string path, string line, CancellationToken ct)
    {
        if (line.AsSpan().ContainsAny('\r', '\n'))
        {
            line = line.TrimEnd('\r', '\n').Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');
        }
        var bytes = Encoding.UTF8.GetBytes(line + "\n");

        await using var stream = OpenForAppend(path);
        // Isolate an interrupted last row so it cannot consume the next record on replay.
        if (stream.CanRead && stream.Length > 0)
        {
            stream.Seek(-1, SeekOrigin.End);
            if (stream.ReadByte() != '\n') stream.WriteByte((byte)'\n');
        }
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static FileStream OpenForAppend(string path)
    {
        try
        {
            return new FileStream(
                path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read,
                bufferSize: 4096, useAsync: true);
        }
        catch (UnauthorizedAccessException)
        {
            // Write-only logs support appending without inspecting the previous row.
            return new FileStream(
                path, FileMode.Append, FileAccess.Write, FileShare.Read,
                bufferSize: 4096, useAsync: true);
        }
    }
}
