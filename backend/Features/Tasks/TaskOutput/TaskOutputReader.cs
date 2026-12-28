namespace AgentStudio.Tasks;

/// <summary>
/// Reads the output of a task after a position. The output is the stored log
/// followed by the live lines of the current run, as in
/// <see cref="AgentStudio.Runner.TaskRunnerService.GetJobOutput"/>.
/// </summary>
internal static class TaskOutputReader
{
    private const int FingerprintBytes = 4096;

    /// <param name="position">The position of the previous answer; any other text starts over.</param>
    /// <param name="logPath">The stored log of the task, or null for an unknown task.</param>
    /// <param name="live">The lines of the current run that are not in the stored log yet.</param>
    /// <param name="attemptId">The run that writes to the stored log when there are no live lines.</param>
    public static TaskOutputResponse Read(string position, string? logPath, CliOutputSnapshot? live, string? attemptId)
    {
        var hasLive = live is { Lines.Count: > 0 };
        var run = TaskOutputPosition.RunToken(hasLive ? $"live:{live!.RunId}" : $"log:{attemptId}");
        var firstLiveLine = hasLive ? live!.FirstLine : 0;
        var nextLiveLine = hasLive ? live!.FirstLine + live.Lines.Count : 0;

        using var log = OpenLog(logPath);
        var length = log?.Length ?? 0;
        var fallbackDate = log is null ? default : File.GetLastWriteTimeUtc(logPath!).Date;

        var known = TaskOutputPosition.Parse(position);
        var follows = known is not null
            && known.Run == run
            && known.NextLiveLine >= firstLiveLine && known.NextLiveLine <= nextLiveLine
            // Lines added to the log during a live run belong before the live lines.
            && (hasLive ? known.LogOffset == length : known.LogOffset <= length)
            && known.LogFingerprint == Fingerprint(log, known.LogOffset)
            && EndsAtLineBreak(log, known.LogOffset, length);

        var lines = new List<CliOutputLine>();
        if (log is not null)
        {
            var start = follows ? SkipOpenLineBreak(log, known!.LogOffset, length) : 0;
            if (start < length)
                lines.AddRange(CliOutputLogParser.Parse(new ByteWindowStream(log, start, length), fallbackDate));
        }
        if (hasLive)
            lines.AddRange(follows ? live!.Lines.Skip((int)(known!.NextLiveLine - firstLiveLine)) : live!.Lines);

        var next = new TaskOutputPosition(run, length, Fingerprint(log, length), nextLiveLine);
        return new TaskOutputResponse(!follows, next.ToString(), lines);
    }

    private static FileStream? OpenLog(string? path)
    {
        if (path is null || !File.Exists(path)) return null;
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    }

    private static string Fingerprint(FileStream? log, long offset)
    {
        if (log is null || offset == 0) return "0";
        var bytes = new byte[Math.Min(offset, FingerprintBytes)];
        log.Seek(offset - bytes.Length, SeekOrigin.Begin);
        var read = log.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        return TaskOutputPosition.Token(bytes[..read]);
    }

    /// <summary>
    /// False when the last line the caller has was still being written and has
    /// grown since, because an answer with later lines cannot correct it.
    /// </summary>
    private static bool EndsAtLineBreak(FileStream? log, long offset, long length)
        => log is null || offset == 0 || offset == length
           || ByteAt(log, offset - 1) == '\n' || ByteAt(log, offset) is '\n' or '\r';

    /// <summary>Skips the line break that ends the last line the caller already has.</summary>
    private static long SkipOpenLineBreak(FileStream log, long offset, long length)
    {
        if (offset == 0 || offset == length || ByteAt(log, offset - 1) == '\n') return offset;
        if (ByteAt(log, offset) == '\r') offset++;
        return offset < length && ByteAt(log, offset) == '\n' ? offset + 1 : offset;
    }

    private static int ByteAt(FileStream log, long offset)
    {
        log.Seek(offset, SeekOrigin.Begin);
        return log.ReadByte();
    }

    /// <summary>
    /// Shows one byte range of the log, so lines a writer appends during the
    /// read are left for the next answer.
    /// </summary>
    private sealed class ByteWindowStream : Stream
    {
        private readonly FileStream _log;
        private long _remaining;

        public ByteWindowStream(FileStream log, long start, long end)
        {
            _log = log;
            _remaining = end - start;
            log.Seek(start, SeekOrigin.Begin);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (buffer.Length > _remaining) buffer = buffer[..(int)_remaining];
            var read = _log.Read(buffer);
            _remaining -= read;
            return read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
