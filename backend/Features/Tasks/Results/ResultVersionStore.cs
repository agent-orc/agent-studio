using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.Git;
using AgentStudio.Shared;

namespace AgentStudio.Tasks;

/// <summary>
/// Owns replacement of the task's current <c>status.md</c>. Before a producer
/// publishes a new result, the prior document is copied into a readable
/// <c>results/history/&lt;n&gt;-&lt;timestamp&gt;/</c> snapshot together with its
/// provenance. The current file remains the compatibility contract consumed by
/// the runner and Studio.
/// </summary>
public sealed class ResultVersionStore
{
    public const string CurrentMetadataPath = ".metadata/current-result.json";
    public const string VersionMetadataFile = "result.json";

    private static readonly ConcurrentDictionary<string, object> PathLocks =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private static readonly TimeSpan SwapRetryBudget = TimeSpan.FromSeconds(10);
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    private readonly TimelineLog? _timeline;
    private readonly ILogger<ResultVersionStore> _logger;
    private readonly GitFactStore? _facts;
    private readonly IConfiguration? _configuration;

    public ResultVersionStore(ILogger<ResultVersionStore> logger, TimelineLog? timeline = null,
        GitFactStore? facts = null, IConfiguration? configuration = null)
    {
        _logger = logger;
        _timeline = timeline;
        _facts = facts;
        _configuration = configuration;
    }

    // Background scaffolding must recheck the document under the same lock
    // as a live Result replacement, including the decision to preserve it.
    internal static object StatusLock(string statusPath)
        => PathLocks.GetOrAdd(statusPath, static _ => new object());

    public ResultWriteOutcome Replace(
        string folderPath,
        string content,
        ResultProducer producer,
        string lane,
        DateTime? producedAtUtc = null,
        string? actor = null)
    {
        var statusPath = Path.Combine(folderPath, "status.md");
        lock (StatusLock(statusPath))
        {
            Directory.CreateDirectory(folderPath);
            var at = NormalizeUtc(producedAtUtc ?? DateTime.UtcNow);
            ResultHistoryVersion? preserved = null;
            if (File.Exists(statusPath))
            {
                var previous = File.ReadAllText(statusPath);
                if (!string.IsNullOrWhiteSpace(previous))
                    preserved = PreserveCurrent(folderPath, previous, lane);
            }

            WriteAtomic(statusPath, content);
            WriteCurrentMetadata(folderPath, new CurrentResultMetadata(at, producer, lane));

            if (preserved is not null)
            {
                IndexLocalVersion(folderPath, preserved);
                _timeline?.Append(
                    folderPath,
                    TimelineEventKinds.ResultReplaced,
                    actor ?? ActorFor(producer.Kind),
                    $"Result replaced by {producer.Label}, previous version kept as #{preserved.Number}",
                    payloadRef: preserved.StatusPath,
                    details: new Dictionary<string, string>
                    {
                        ["producer"] = producer.Label,
                        ["producerKind"] = producer.Kind,
                        ["previousVersion"] = preserved.Number.ToString(CultureInfo.InvariantCulture),
                        ["lane"] = lane,
                    });
            }

            return new ResultWriteOutcome(true, preserved, null);
        }
    }

    private void IndexLocalVersion(string folderPath, ResultHistoryVersion version)
    {
        if (_facts is null) return;
        var path = Path.Combine(folderPath, version.StatusPath.Replace('/', Path.DirectorySeparatorChar));
        var markdown = BoundedFileRead.ReadAllTextOrNull(path, BoundedFileRead.SidecarBytes);
        if (markdown is null) return;
        var fields = ResultHistoryContent.ParseFields(markdown);
        var watchPath = _configuration?.GetSection("WatchPaths").GetChildren()
            .Select(entry => entry["Path"])
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Where(path => Path.GetFullPath(folderPath).StartsWith(
                Path.GetFullPath(path!).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            .OrderByDescending(path => path!.Length).FirstOrDefault()
            ?? FallbackWatchPath(folderPath);
        var taskKey = TaskIdentity.CreateKey(watchPath, ResolveTaskId(folderPath));
        try
        {
            _facts.UpsertResultVersion(new GitResultVersionFact(taskKey,
                $"local-{version.Number:0000}", version.Producer.Label, version.Producer.Kind,
                version.Lane,
                int.TryParse(version.Producer.Attempt, CultureInfo.InvariantCulture, out var run) ? run : null,
                fields.Result, null, version.ProducedAtUtc, ResultHistoryContent.Hash(markdown),
                null, "task-folder", version.StatusPath, fields.Result, fields.Case, version.Number));
        }
        catch (Exception ex)
        {
            // The result file remains authoritative. A later background import
            // recovers this derived row without changing the published result.
            _logger.LogWarning(ex, "result-version index failed folder={Folder}", folderPath);
        }
    }

    private static string FallbackWatchPath(string folderPath)
    {
        var parent = Directory.GetParent(folderPath);
        var grandparent = parent?.Parent;
        return string.Equals(grandparent?.Name, TaskStorageLayout.JobsDirName, StringComparison.Ordinal)
            ? grandparent?.Parent?.FullName ?? folderPath
            : grandparent?.FullName ?? folderPath;
    }

    private static string ResolveTaskId(string folderPath)
    {
        var folderId = Path.GetFileName(folderPath);
        var jobsDir = Directory.GetParent(folderPath)?.Parent;
        if (!string.Equals(jobsDir?.Name, TaskStorageLayout.JobsDirName, StringComparison.Ordinal))
            return folderId;
        try
        {
            var raw = BoundedFileRead.ReadAllTextOrNull(
                Path.Combine(folderPath, "task.json"), BoundedFileRead.SidecarBytes);
            if (raw is null) return folderId;
            using var document = JsonDocument.Parse(raw);
            return document.RootElement.TryGetProperty("id", out var id)
                && id.ValueKind == JsonValueKind.String
                && id.GetString() is { Length: > 0 } value ? value : folderId;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return folderId;
        }
    }

    public IReadOnlyList<ResultHistoryVersion> ReadLocalHistory(string folderPath)
    {
        var historyRoot = Path.Combine(folderPath, "results", "history");
        if (!Directory.Exists(historyRoot)) return [];

        var result = new List<ResultHistoryVersion>();
        foreach (var metadataPath in Directory.EnumerateFiles(
                     historyRoot, VersionMetadataFile, SearchOption.AllDirectories))
        {
            try
            {
                // Version metadata is a small sidecar; one oversized file in
                // the history tree is skipped like an invalid one (AGT-2991).
                var raw = BoundedFileRead.ReadAllTextOrNull(metadataPath, BoundedFileRead.SidecarBytes);
                if (raw is null)
                {
                    _logger.LogDebug("result-history: ignored oversized metadata {Path}", metadataPath);
                    continue;
                }
                var metadata = JsonSerializer.Deserialize<ResultHistoryVersion>(raw, Json);
                if (metadata is null) continue;
                var versionDir = Path.GetDirectoryName(metadataPath)!;
                var statusPath = Path.Combine(versionDir, "status.md");
                if (!File.Exists(statusPath)) continue;
                result.Add(metadata with
                {
                    StatusPath = Path.GetRelativePath(folderPath, statusPath).Replace('\\', '/'),
                    DeliverablesPath = File.Exists(Path.Combine(versionDir, "deliverables.md"))
                        ? Path.GetRelativePath(folderPath, Path.Combine(versionDir, "deliverables.md")).Replace('\\', '/')
                        : null,
                });
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "result-history: ignored invalid metadata {Path}", metadataPath);
            }
        }

        return result.OrderByDescending(item => item.Number).ToList();
    }

    /// <summary>
    /// Every local version with its markdown, from one pass over the history
    /// tree. Versions whose status.md vanished between listing and reading are
    /// left out.
    /// </summary>
    public IReadOnlyList<(ResultHistoryVersion Version, string Markdown)> ReadLocalVersions(string folderPath)
    {
        var result = new List<(ResultHistoryVersion, string)>();
        foreach (var version in ReadLocalHistory(folderPath))
        {
            var full = Path.GetFullPath(Path.Combine(folderPath, version.StatusPath.Replace('/', Path.DirectorySeparatorChar)));
            try
            {
                var markdown = BoundedFileRead.ReadAllTextOrNull(full, BoundedFileRead.SidecarBytes);
                if (markdown is not null) result.Add((version, markdown));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "result-history: ignored unreadable version {Path}", full);
            }
        }
        return result;
    }

    public string? ReadLocalVersion(string folderPath, int number)
    {
        var match = ReadLocalHistory(folderPath).SingleOrDefault(item => item.Number == number);
        if (match is null) return null;
        var full = Path.GetFullPath(Path.Combine(folderPath, match.StatusPath.Replace('/', Path.DirectorySeparatorChar)));
        return File.Exists(full) ? File.ReadAllText(full) : null;
    }

    private ResultHistoryVersion PreserveCurrent(string folderPath, string content, string fallbackLane)
    {
        var current = ReadCurrentMetadata(folderPath)
            ?? InferCurrent(folderPath, content, fallbackLane);
        var number = NextNumber(folderPath);
        var stamp = current.ProducedAtUtc.ToString("yyyyMMddTHHmmssfffZ", CultureInfo.InvariantCulture);
        var relativeDir = Path.Combine("results", "history", $"{number:0000}-{stamp}");
        var directory = Path.Combine(folderPath, relativeDir);
        while (Directory.Exists(directory))
        {
            number++;
            relativeDir = Path.Combine("results", "history", $"{number:0000}-{stamp}");
            directory = Path.Combine(folderPath, relativeDir);
        }

        Directory.CreateDirectory(directory);
        var status = Path.Combine(directory, "status.md");
        WriteAtomic(status, content);
        var deliverablesSource = Path.Combine(folderPath, "results", "deliverables.md");
        string? deliverablesRelative = null;
        if (File.Exists(deliverablesSource))
        {
            var destination = Path.Combine(directory, "deliverables.md");
            File.Copy(deliverablesSource, destination, overwrite: false);
            deliverablesRelative = Path.GetRelativePath(folderPath, destination).Replace('\\', '/');
        }

        var version = new ResultHistoryVersion(
            Number: number,
            ProducedAtUtc: current.ProducedAtUtc,
            Producer: current.Producer,
            Lane: current.Lane,
            StatusPath: Path.GetRelativePath(folderPath, status).Replace('\\', '/'),
            DeliverablesPath: deliverablesRelative);
        WriteAtomic(
            Path.Combine(directory, VersionMetadataFile),
            JsonSerializer.Serialize(version, Json));
        return version;
    }

    private CurrentResultMetadata InferCurrent(string folderPath, string content, string fallbackLane)
    {
        var marker = content.Contains(TaskTransitionService.ResultScaffoldMarker, StringComparison.Ordinal);
        var producer = marker
            ? ResultProducer.Scaffold()
            : InferGeneratedProducer(folderPath);
        var at = File.GetLastWriteTimeUtc(Path.Combine(folderPath, "status.md"));
        if (at == DateTime.MinValue) at = DateTime.UtcNow;
        return new CurrentResultMetadata(NormalizeUtc(at), producer, fallbackLane);
    }

    private static ResultProducer InferGeneratedProducer(string folderPath)
    {
        try
        {
            var path = Path.Combine(folderPath, AgentStudio.Docs.FileGenerationIndex.RelativePath);
            if (File.Exists(path))
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                var entries = JsonSerializer.Deserialize<List<FileGenerationMeta>>(stream, Json) ?? [];
                var status = entries.LastOrDefault(item =>
                    string.Equals(item.File.Replace('\\', '/'), "status.md", StringComparison.OrdinalIgnoreCase));
                if (status?.RunIndex is int runIndex)
                    return ResultProducer.RunAttempt(runIndex.ToString(CultureInfo.InvariantCulture));
            }
        }
        catch (Exception ex)
        {
            // A legacy result remains valuable even when its optional provenance sidecar is corrupt.
            SilentCatch.Note(ex, "ResultVersionStore: invalid legacy generation metadata");
        }
        return ResultProducer.RunAttempt();
    }

    private CurrentResultMetadata? ReadCurrentMetadata(string folderPath)
    {
        var path = Path.Combine(folderPath, CurrentMetadataPath);
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<CurrentResultMetadata>(File.ReadAllText(path), Json);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "result-history: ignored invalid current metadata {Path}", path);
            return null;
        }
    }

    private static void WriteCurrentMetadata(string folderPath, CurrentResultMetadata metadata)
        => WriteAtomic(
            Path.Combine(folderPath, CurrentMetadataPath),
            JsonSerializer.Serialize(metadata, Json));

    private int NextNumber(string folderPath)
        => ReadLocalHistory(folderPath).Select(item => item.Number).DefaultIfEmpty(0).Max() + 1;

    private static void WriteAtomic(string path, string content)
        => WriteAtomic(path, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content));

    internal static void WriteAtomic(string path, byte[] content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, content);
            MoveWithRetry(temp, path);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static void MoveWithRetry(string temp, string path)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                File.Move(temp, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (
                ex is IOException or UnauthorizedAccessException
                && started.Elapsed < SwapRetryBudget)
            {
                Thread.Sleep(1);
            }
        }
    }

    private static DateTime NormalizeUtc(DateTime value)
        => value.Kind == DateTimeKind.Utc ? value : value.ToUniversalTime();

    private static string ActorFor(string producerKind) => producerKind switch
    {
        ResultProducerKinds.RunAttempt => TimelineActors.Agent,
        ResultProducerKinds.ReviewAttempt => TimelineActors.Orchestrator,
        ResultProducerKinds.ExternalCompletion => TimelineActors.External,
        _ => TimelineActors.System,
    };
}

public static class ResultProducerKinds
{
    public const string RunAttempt = "run-attempt";
    public const string ReviewAttempt = "review-attempt";
    public const string ExternalCompletion = "external-completion";
    public const string Scaffold = "scaffold";
}

public sealed record ResultProducer(string Kind, string Label, string? Attempt = null)
{
    public static ResultProducer RunAttempt(string? attempt = null) => new(
        ResultProducerKinds.RunAttempt,
        attempt is null ? "run attempt" : $"run attempt #{attempt}",
        attempt);

    public static ResultProducer ReviewAttempt(string? attempt = null) => new(
        ResultProducerKinds.ReviewAttempt,
        attempt is null ? "review attempt" : $"review attempt #{attempt}",
        attempt);

    public static ResultProducer ExternalCompletion(string? source = null) => new(
        ResultProducerKinds.ExternalCompletion,
        string.IsNullOrWhiteSpace(source) ? "external completion" : $"external completion ({source})",
        source);

    public static ResultProducer Scaffold() => new(ResultProducerKinds.Scaffold, "scaffold");
}

public sealed record CurrentResultMetadata(DateTime ProducedAtUtc, ResultProducer Producer, string Lane);

public sealed record ResultHistoryVersion(
    int Number,
    DateTime ProducedAtUtc,
    ResultProducer Producer,
    string Lane,
    string StatusPath,
    string? DeliverablesPath);

public sealed record ResultWriteOutcome(bool Success, ResultHistoryVersion? Preserved, string? Error);
