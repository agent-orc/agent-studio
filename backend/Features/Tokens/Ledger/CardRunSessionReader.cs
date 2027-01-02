using System.Collections.Concurrent;
using System.Text.Json;
using AgentStudio.Shared;
using AgentStudio.Tasks;

namespace AgentStudio.Tokens;

/// <summary>
/// The run facts beside a card's receipt that <see cref="ContinuedConversationUsage"/>
/// needs: its session events, and for a few days of receipts the usage frames in
/// its log. Both are kept against the length and write time of their file, so an
/// unchanged card costs one file stat.
/// </summary>
internal sealed class CardRunSessionReader
{
    /// <summary>
    /// AGT-5646: from this commit on a receipt writer could store the difference
    /// itself. Its rows carry no mark until AGT-5866 added one.
    /// </summary>
    internal static readonly DateTime DifferenceWriterSince = new(2026, 12, 28, 15, 38, 12, DateTimeKind.Utc);

    private readonly ConcurrentDictionary<string, (FileStamp Stamp, IReadOnlyList<SessionEvent> Runs)> _runs = new();
    private readonly ConcurrentDictionary<string, (FileStamp Stamp, HashSet<FrameUsage> Frames)> _frames = new();

    public IReadOnlyList<SessionEvent> Runs(string folder)
    {
        var path = TaskPaths.SessionEventsLog(folder);
        if (FileStamp.Of(path) is not { } stamp) return [];
        if (_runs.TryGetValue(path, out var known) && known.Stamp == stamp) return known.Runs;
        IReadOnlyList<SessionEvent> runs;
        try
        {
            runs = TaskSessionLog.ReadSessionEventsInFolder(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SilentCatch.Note(ex, "CardRunSessionReader: without its runs a card's records count in full until the next read");
            return [];
        }
        _runs[path] = (stamp, runs);
        return runs;
    }

    /// <summary>
    /// True when a session receipt from the days without a mark does not appear in
    /// the card's log as a total, so the writer had already taken the earlier runs
    /// off. False when the log shows the total, or when it can prove nothing.
    /// </summary>
    public bool WrittenAsDifference(string folder, OrchestratorLogEntry entry)
    {
        if (entry.TokenUsage is not { } usage || entry.Ts.ToUniversalTime() < DifferenceWriterSince
            || TokenLedgerDuplicates.UsageIdentity(entry.ParticipantId)?.StartsWith("scope:", StringComparison.Ordinal) != true)
            return false;
        var frames = Frames(TaskPaths.CliOutputLog(folder));
        return frames.Count > 0 && !frames.Contains(new FrameUsage(usage.InputTokens, usage.OutputTokens,
            usage.CacheReadTokens, usage.CacheCreationTokens));
    }

    private HashSet<FrameUsage> Frames(string path)
    {
        if (FileStamp.Of(path) is not { } stamp) return [];
        if (_frames.TryGetValue(path, out var known) && known.Stamp == stamp) return known.Frames;
        var frames = new HashSet<FrameUsage>();
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                if (line.Contains("\"modelUsage\"", StringComparison.Ordinal)) AddFrames(line, frames);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SilentCatch.Note(ex, "CardRunSessionReader: an unreadable log proves nothing about a receipt");
            return [];
        }
        _frames[path] = (stamp, frames);
        return frames;
    }

    private static void AddFrames(string line, HashSet<FrameUsage> frames)
    {
        var start = line.IndexOf('{');
        if (start < 0) return;
        try
        {
            using var document = JsonDocument.Parse(line.AsMemory(start));
            if (!document.RootElement.TryGetProperty("modelUsage", out var models)
                || models.ValueKind != JsonValueKind.Object) return;
            foreach (var model in models.EnumerateObject())
                if (model.Value.ValueKind == JsonValueKind.Object)
                    frames.Add(new FrameUsage(Read(model.Value, "inputTokens"), Read(model.Value, "outputTokens"),
                        Read(model.Value, "cacheReadInputTokens"), Read(model.Value, "cacheCreationInputTokens")));
        }
        catch (JsonException ex)
        {
            SilentCatch.Note(ex, "CardRunSessionReader: a torn log line is no usage frame");
        }
    }

    private static long Read(JsonElement usage, string name)
        => usage.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt64(out var tokens) ? tokens : 0;

    private readonly record struct FrameUsage(long Input, long Output, long CacheRead, long CacheWrite);

    private readonly record struct FileStamp(long Length, DateTime WriteUtc)
    {
        public static FileStamp? Of(string path)
        {
            var file = new FileInfo(path);
            return file.Exists ? new FileStamp(file.Length, file.LastWriteTimeUtc) : null;
        }
    }
}
