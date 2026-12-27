using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentStudio.Shared;

public sealed record TaskCoreLookup(TaskCoreRecord? Record, bool Warming);

/// <summary>
/// Immutable per-task facts, materialized by the task index or a durable writer.
/// No sidecar is opened by the core endpoint.
/// </summary>
public sealed record TaskCoreRecord
{
    // Commit facts feed only the versioned Git resource and the last session
    // usage feeds only the usage resource. Excluding them from core
    // serialization and its hash keeps ref and usage churn off the core path.
    [JsonIgnore] public IReadOnlyList<TaskCommitInfo> Commits { get; init; } = [];
    [JsonIgnore] public TaskCommitInfo? Commit { get; init; }
    [JsonIgnore] public SessionUsage? LastUsage { get; init; }
    public string Id { get; init; } = "";
    public string TaskKey { get; init; } = "";
    public string? Key { get; init; }
    public string WatchPath { get; init; } = "";
    public string FolderPath { get; init; } = "";
    public string ProjectName { get; init; } = "";
    public string Title { get; init; } = "";
    public string? Summary { get; init; }
    public string? ShortVersion { get; init; }
    public bool ShortVersionGenerated { get; init; }
    [JsonPropertyName("goal")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TaskGoalLink? Goal { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentStudio.TaskServer.Contracts.MagazineDeliverableDeclaration? MagazineDeliverable { get; init; }
    public string State { get; init; } = "";
    public string? ArchiveState { get; init; }
    public DateTime EnteredLaneAt { get; init; }
    public string? Phase { get; init; }
    public DateTime? PhaseEnteredAt { get; init; }
    public int Order { get; init; }
    public string Mode { get; init; } = "coding";
    public string Kind { get; init; } = "task";
    public string TaskType { get; init; } = "chore";
    public bool Released { get; init; }
    public bool PendingIntent { get; init; }
    public string? Model { get; init; }
    public bool ModelExplicit { get; init; }
    public string PinMode { get; init; } = "preference";
    public string? ThinkingLevel { get; init; }
    public bool ThinkingLevelExplicit { get; init; }
    public string? CliType { get; init; }
    public string? ContextMode { get; init; }
    public bool? UseOwnSession { get; init; }
    public bool AllowWebAccess { get; init; }
    public bool NoBranchExpected { get; init; }
    public string? BlockerType { get; init; }
    public string? BlockerCondition { get; init; }
    public string? BlockerStatus { get; init; }
    public string? BlockerDescription { get; init; }
    public TaskCoreOutcomeIssue? OutcomeIssue { get; init; }
    public string? NeedsInput { get; init; }
    public bool DependencyBlocked { get; init; }
    public string DependencyState { get; init; } = "ready";
    public IReadOnlyList<TaskCoreDependency> Dependencies { get; init; } = [];
    public IReadOnlyList<string> DependsOn { get; init; } = [];
    public IReadOnlyList<string> BlockedBy { get; init; } = [];
    public TaskCoreText Status { get; init; } = TaskCoreText.Missing;
    public TaskCoreText Prompt { get; init; } = TaskCoreText.Missing;
    public TaskCoreTimeline Timeline { get; init; } = TaskCoreTimeline.Missing;
    internal TaskCoreSourceStamp StatusStamp { get; init; }
    internal TaskCoreSourceStamp PromptStamp { get; init; }
    internal TaskCoreSourceStamp TimelineStamp { get; init; }
    public long Version { get; init; }

    /// <summary>The resident task fact this record projects; never serialized.</summary>
    internal TaskInfo? Source { get; init; }

    public static TaskCoreRecord Create(TaskInfo info, WaitsOnStatus? waitsOn = null,
        TaskCoreRecord? previous = null, bool forceSidecars = false)
    {
        var dir = info.FolderPath;
        var statusPath = Path.Combine(dir, "status.md");
        var promptPath = Path.Combine(dir, "prompt.md");
        var timelinePath = TaskPaths.TimelineLog(dir);
        var statusStamp = TaskCoreSourceStamp.Read(statusPath);
        var promptStamp = TaskCoreSourceStamp.Read(promptPath);
        var timelineStamp = TaskCoreSourceStamp.Read(timelinePath);
        var reuse = !forceSidecars && previous?.FolderPath == dir;
        // AGT-3793: an unchanged fact (the index keeps the instance of an
        // unchanged archived folder) with unchanged sidecars projects to the
        // same record. Rebuilding it serialized and hashed every archived card
        // on each index refresh of an idle board.
        if (reuse && ReferenceEquals(previous!.Source, info)
            && previous.Status.State != "stale" && previous.Prompt.State != "stale"
            && previous.Timeline.State != "stale"
            && statusStamp == previous.StatusStamp && promptStamp == previous.PromptStamp
            && timelineStamp == previous.TimelineStamp)
            return previous.WithDependencies(info, waitsOn);
        var status = reuse && previous!.Status.State != "stale" && statusStamp == previous.StatusStamp
            ? previous.Status : TaskCoreText.Read(statusPath, 1024);
        var prompt = reuse && previous!.Prompt.State != "stale" && promptStamp == previous.PromptStamp
            ? previous.Prompt : TaskCoreText.Read(promptPath, 2048);
        var timeline = reuse && previous!.Timeline.State != "stale" && timelineStamp == previous.TimelineStamp
            ? previous.Timeline : TaskCoreTimeline.Read(timelinePath);
        var record = new TaskCoreRecord
        {
            Id = info.Id, TaskKey = info.TaskKey, Key = info.Key,
            WatchPath = info.WatchPath, FolderPath = info.FolderPath,
            Commits = info.Commits.ToArray(), Commit = info.Commit,
            LastUsage = info.LastUsage,
            ProjectName = Limit(info.ProjectName, 128)!,
            Title = Limit(info.Title, 1024)!, Summary = info.Summary,
            ShortVersion = info.ShortVersion, ShortVersionGenerated = info.ShortVersionGenerated, State = info.State, MagazineDeliverable = info.MagazineDeliverable,
            Goal = info.Goal,
            ArchiveState = info.ArchiveState, EnteredLaneAt = info.EnteredLaneAt,
            Phase = info.Phase, PhaseEnteredAt = info.PhaseEnteredAt,
            Order = info.Order, Mode = info.Mode, Kind = info.Kind, TaskType = info.TaskType,
            Released = info.Released, PendingIntent = info.PendingIntent is not null,
            Model = info.Model, ModelExplicit = info.ModelExplicit, PinMode = info.PinMode,
            ThinkingLevel = info.ThinkingLevel, ThinkingLevelExplicit = info.ThinkingLevelExplicit,
            CliType = info.CliType, ContextMode = info.ContextMode,
            UseOwnSession = info.UseOwnSession, AllowWebAccess = info.AllowWebAccess,
            NoBranchExpected = info.NoBranchExpected,
            BlockerType = info.ParkedBlocker?.BlockerType,
            BlockerCondition = info.ParkedBlocker?.ConditionKind,
            BlockerStatus = info.ParkedBlocker?.RecallStatus,
            BlockerDescription = Limit(info.ParkedBlocker?.ConditionDescription, 256),
            OutcomeIssue = info.OutcomeIssue is { } issue
                ? new TaskCoreOutcomeIssue(issue.Kind,
                    issue.Severity, Limit(issue.Label, 80)!,
                    Limit(issue.Summary, 256)!) : null,
            NeedsInput = Limit(info.NeedsInput?.FirstLine, 256),
            Status = status, Prompt = prompt, Timeline = timeline,
            StatusStamp = statusStamp, PromptStamp = promptStamp, TimelineStamp = timelineStamp,
            Source = info,
        };
        return record.WithDependencies(info, waitsOn);
    }

    /// <summary>Recompute graph-derived facts from resident task facts, without opening sidecars.</summary>
    public TaskCoreRecord WithDependencies(TaskInfo info, WaitsOnStatus? waitsOn)
    {
        var blocked = waitsOn?.Blocked == true;
        var state = info.References.DependsOn.Count > 0 && waitsOn is null ? "warming" : "ready";
        // A single sidecar update republishes the graph for every resident task.
        // Preserve unchanged records instead of serializing and hashing the
        // entire workspace again for each CLI flush or timeline append. The
        // comparison reads the inputs in place: this runs for every card on
        // every publication, so it must not allocate (AGT-3369).
        if (Version != 0 && DependencyBlocked == blocked && DependencyState == state
            && SameDependencies(waitsOn)
            && SameHead(DependsOn, info.References.DependsOn, static edge => edge.Key)
            && SameHead(BlockedBy, info.References.BlockedBy, static key => key))
            return this;

        var dependencies = waitsOn?.Items.Take(16).Select(item => new TaskCoreDependency(
            item.Key, item.Resolved, item.Fulfilled,
            item.ReleaseGate, item.WaitingForRelease, item.Unsatisfiable)).ToArray() ?? [];
        var dependsOn = info.References.DependsOn.Take(16).Select(edge => edge.Key).ToArray();
        var blockedBy = info.References.BlockedBy.Take(16).ToArray();

        var record = this with
        {
            DependencyBlocked = blocked,
            DependencyState = state,
            Dependencies = dependencies,
            DependsOn = dependsOn,
            BlockedBy = blockedBy,
            Version = 0,
        };
        // Hash every published field. Unchanged facts retain the same validator.
        return record with { Version = VersionOf(record) };
    }

    [ThreadStatic] private static ArrayBufferWriter<byte>? t_versionBuffer;
    [ThreadStatic] private static Utf8JsonWriter? t_versionWriter;
    private const int RetainedVersionBufferBytes = 64 * 1024;

    /// <summary>
    /// The validator: the first eight bytes of the SHA-256 of the record's
    /// default JSON, the same bytes <see cref="JsonSerializer.SerializeToUtf8Bytes{TValue}(TValue, JsonSerializerOptions?)"/>
    /// writes. An index refresh hashes every changed card; AGT-4744 serializes
    /// into a per-thread buffer instead of a new array per card, because the
    /// refresh's <c>JsonSerializer.WriteBytes</c> was the allocation that met
    /// the heap limit on 6 December 2026.
    /// </summary>
    internal static long VersionOf(TaskCoreRecord record)
    {
        var buffer = t_versionBuffer ??= new ArrayBufferWriter<byte>(8 * 1024);
        var writer = t_versionWriter ??= new Utf8JsonWriter(buffer);
        buffer.ResetWrittenCount();
        writer.Reset(buffer);
        try
        {
            JsonSerializer.Serialize(writer, record);
            writer.Flush();
            Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(buffer.WrittenSpan, hash);
            return BitConverter.ToInt64(hash);
        }
        finally
        {
            // A rare oversized record must not stay resident on this thread.
            if (buffer.Capacity > RetainedVersionBufferBytes)
            {
                t_versionBuffer = null;
                t_versionWriter = null;
            }
        }
    }

    private bool SameDependencies(WaitsOnStatus? waitsOn)
    {
        var items = waitsOn?.Items;
        var count = items is null ? 0 : Math.Min(items.Count, 16);
        if (Dependencies.Count != count) return false;
        for (var i = 0; i < count; i++)
        {
            var item = items![i];
            var current = Dependencies[i];
            if (current.Key != item.Key || current.Resolved != item.Resolved
                || current.Fulfilled != item.Fulfilled || current.ReleaseGate != item.ReleaseGate
                || current.WaitingForRelease != item.WaitingForRelease
                || current.Unsatisfiable != item.Unsatisfiable)
                return false;
        }
        return true;
    }

    private static bool SameHead<T>(IReadOnlyList<string> current, List<T> source, Func<T, string> key)
    {
        var count = Math.Min(source.Count, 16);
        if (current.Count != count) return false;
        for (var i = 0; i < count; i++)
            if (!string.Equals(current[i], key(source[i]), StringComparison.Ordinal)) return false;
        return true;
    }

    internal static string? Limit(string? value, int maxBytes)
    {
        if (value is null) return null;
        if (value.Length <= maxBytes && Encoding.UTF8.GetByteCount(value) <= maxBytes)
            return value;
        var length = 0;
        var bytes = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (bytes + rune.Utf8SequenceLength > maxBytes) break;
            length += rune.Utf16SequenceLength;
            bytes += rune.Utf8SequenceLength;
        }
        return value[..length];
    }
}

internal readonly record struct TaskCoreSourceStamp(long Bytes, long WriteTicks)
{
    public static TaskCoreSourceStamp Read(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? new TaskCoreSourceStamp(file.Length, file.LastWriteTimeUtc.Ticks) : new(-1, 0);
    }
}

public sealed record TaskCoreDependency(string Key, bool Resolved, bool Fulfilled,
    bool ReleaseGate, bool WaitingForRelease, bool Unsatisfiable);

public sealed record TaskCoreOutcomeIssue(string Kind, string Severity, string Label, string Summary);

public sealed record TaskCoreText(string State, string? Text, long OriginalBytes, string? Hash, string? Cursor)
{
    public static readonly TaskCoreText Missing = new("missing", null, 0, null, null);

    public static TaskCoreText Read(string path, int limit)
    {
        try
        {
            if (!File.Exists(path)) return Missing;
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var prefix = new MemoryStream(limit + 4);
            var buffer = new byte[8192];
            long originalBytes = 0;
            int read;
            while ((read = file.Read(buffer)) > 0)
            {
                digest.AppendData(buffer.AsSpan(0, read));
                if (prefix.Length < limit + 4)
                    prefix.Write(buffer, 0, Math.Min(read, limit + 4 - (int)prefix.Length));
                originalBytes += read;
            }
            var hash = Convert.ToHexString(digest.GetHashAndReset()).ToLowerInvariant();
            var text = Encoding.UTF8.GetString(prefix.ToArray());
            var head = TaskCoreRecord.Limit(text, limit)!;
            return new TaskCoreText("ready", head, originalBytes, hash,
                originalBytes > Encoding.UTF8.GetByteCount(head) ? Encoding.UTF8.GetByteCount(head).ToString() : null);
        }
        catch (IOException) { return new TaskCoreText("stale", null, 0, null, null); }
        catch (UnauthorizedAccessException) { return new TaskCoreText("stale", null, 0, null, null); }
    }
}

public sealed record TaskCoreEvent(long Sequence, DateTime Ts, string Kind, string Actor, string? RunId, string Summary);

public sealed record TaskCoreTimeline(string State, IReadOnlyList<TaskCoreEvent> Events,
    long OriginalBytes, string? Hash, string? Cursor)
{
    public static readonly TaskCoreTimeline Missing = new("missing", [], 0, null, null);
    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

    public static TaskCoreTimeline Read(string path)
    {
        try
        {
            if (!File.Exists(path)) return Missing;
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var originalBytes = file.Length;
            var hash = Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
            var recent = new Queue<TaskCoreEvent>();
            long sequence = 0;
            foreach (var line in File.ReadLines(path))
            {
                sequence++;
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var evt = JsonSerializer.Deserialize<TimelineEvent>(line, ReadOptions);
                    if (evt is null) continue;
                    recent.Enqueue(new TaskCoreEvent(sequence, evt.Ts,
                        evt.Kind, evt.Actor,
                        evt.RunId, TaskCoreRecord.Limit(evt.Summary, 96)!));
                    if (recent.Count > 5) recent.Dequeue();
                }
                catch (JsonException ex) { SilentCatch.Note(ex, "Task core: skip torn timeline row."); }
            }
            var events = recent.ToArray();
            // Shorten display summaries before dropping older events. Event
            // identities remain intact within the 2 KiB timeline envelope.
            var summaryLimit = 96;
            while (JsonSerializer.SerializeToUtf8Bytes(events).Length > 1250 && summaryLimit > 0)
            {
                summaryLimit /= 2;
                events = events.Select(evt => evt with
                { Summary = TaskCoreRecord.Limit(evt.Summary, summaryLimit)! }).ToArray();
            }
            while (events.Length > 0 && JsonSerializer.SerializeToUtf8Bytes(events).Length > 1250)
                events = events[1..];
            return new TaskCoreTimeline("ready", events, originalBytes, hash,
                events.Length > 0 && events[0].Sequence > 1 ? (events[0].Sequence - 1).ToString() : null);
        }
        catch (IOException) { return new TaskCoreTimeline("stale", [], 0, null, null); }
        catch (UnauthorizedAccessException) { return new TaskCoreTimeline("stale", [], 0, null, null); }
    }
}
