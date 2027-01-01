using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace AgentStudio.Improvements;

/// <summary>
/// One JSON file per project and day (<c>&lt;root&gt;/&lt;project id&gt;/yyyy-MM-dd.json</c>)
/// under the installation's local state root. A file appears complete or not at all.
/// </summary>
public sealed class ImprovementLossStore(string root, ILogger<ImprovementLossStore> logger)
{
    public const int RetentionDays = 400;
    private const string DayFormat = "yyyy-MM-dd";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly IAtomicJsonFileWriter _writer = new AtomicJsonFileWriter();
    /// <summary>Unreadable files that are already in the log of this process.</summary>
    private readonly ConcurrentDictionary<string, byte> _reported = new(StringComparer.Ordinal);

    public string Root => root;

    public static bool TryParseDay(string? value, out DateOnly day)
        => DateOnly.TryParseExact(value, DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out day);

    /// <summary>Stores the list of its day and deletes the lists of every project that are older than <see cref="RetentionDays"/>.</summary>
    public void Write(string projectId, ImprovementLossList list)
    {
        var day = list.Day ?? throw new ArgumentException("A stored list needs its day.", nameof(list));
        _writer.WriteJson(PathFor(projectId, day), list, Json);
        DeleteBefore(day.AddDays(-RetentionDays));
    }

    public ImprovementLossList? Read(string projectId, DateOnly day) => Read(projectId, day, out _);

    /// <summary>
    /// <paramref name="inaccessible"/> is true when the file exists but cannot be
    /// read now. It may hold a good list, so a caller must not overwrite it or
    /// store a result that takes the list for missing.
    /// </summary>
    public ImprovementLossList? Read(string projectId, DateOnly day, out bool inaccessible)
        => ReadFile(PathFor(projectId, day), day, out inaccessible);

    /// <summary>The newest readable list, or null when the project has none.</summary>
    public ImprovementLossList? ReadNewest(string projectId)
        => Files(Path.Combine(root, projectId)).OrderByDescending(f => f.Day)
            .Select(f => ReadFile(f.Path, f.Day, out _)).FirstOrDefault(list => list is not null);

    private ImprovementLossList? ReadFile(string path, DateOnly day, out bool inaccessible)
    {
        inaccessible = false;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var list = JsonSerializer.Deserialize<ImprovementLossList>(stream, Json);
            if (list?.Day != day || list.Losses is null || list.ExcludedHours is null
                || list.Losses.Any(row => row is null || row.Key is null || row.Examples is null))
                throw new JsonException("The stored list needs the matching day, loss rows and excluded hours.");
            return list;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            SilentCatch.Note(ex, "ImprovementLossStore: no list for this day.");
            return null;
        }
        catch (JsonException ex)
        {
            ReportOnce(path, ex);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            inaccessible = true;
            ReportOnce(path, ex);
            return null;
        }
    }

    private void ReportOnce(string path, Exception ex)
    {
        if (_reported.TryAdd(path, 0))
            logger.LogWarning(ex, "improvement-losses-unreadable path={Path} reason={Reason}; the list counts as missing", path, ex.Message);
    }

    private void DeleteBefore(DateOnly oldest)
    {
        foreach (var file in Directory.EnumerateDirectories(root).SelectMany(Files).Where(f => f.Day < oldest).ToList())
        {
            try
            {
                File.Delete(file.Path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                SilentCatch.Warn(ex, $"ImprovementLossStore: could not delete {file.Path}; the next write tries again.");
            }
        }
    }

    private static IEnumerable<(string Path, DateOnly Day)> Files(string folder)
    {
        if (!Directory.Exists(folder)) yield break;
        foreach (var path in Directory.EnumerateFiles(folder, "*.json"))
            if (TryParseDay(Path.GetFileNameWithoutExtension(path), out var day))
                yield return (path, day);
    }

    private string PathFor(string projectId, DateOnly day)
        => Path.Combine(root, projectId, day.ToString(DayFormat, CultureInfo.InvariantCulture) + ".json");
}
