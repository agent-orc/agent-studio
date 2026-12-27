using System.Globalization;
using System.Text.Json;

namespace AgentStudio.Improvements;

/// <summary>
/// One JSON file per project and day (<c>&lt;root&gt;/&lt;project id&gt;/yyyy-MM-dd.json</c>)
/// under the installation's local state root. A file appears complete or not at all.
/// </summary>
public sealed class ImprovementLossStore(string root)
{
    public const int RetentionDays = 400;
    private const string DayFormat = "yyyy-MM-dd";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly IAtomicJsonFileWriter _writer = new AtomicJsonFileWriter();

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

    public ImprovementLossList? Read(string projectId, DateOnly day) => ReadFile(PathFor(projectId, day));

    /// <summary>The newest readable list, or null when the project has none.</summary>
    public ImprovementLossList? ReadNewest(string projectId)
        => Files(Path.Combine(root, projectId)).OrderByDescending(f => f.Day)
            .Select(f => ReadFile(f.Path)).FirstOrDefault(list => list is not null);

    private static ImprovementLossList? ReadFile(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<ImprovementLossList>(stream, Json);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            SilentCatch.Note(ex, "ImprovementLossStore: no list for this day.");
            return null;
        }
        catch (JsonException ex)
        {
            SilentCatch.Warn(ex, $"ImprovementLossStore: unreadable list {path}; it counts as missing.");
            return null;
        }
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
