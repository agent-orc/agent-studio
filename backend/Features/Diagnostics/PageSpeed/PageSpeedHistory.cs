using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentStudio.StudioData;

namespace AgentStudio.Diagnostics;

/// <summary>
/// The measurements of the last 50 deploys in the data repository of the installation, one file
/// per deploy. Reads parse the published snapshot once and start no Git.
/// </summary>
internal sealed class PageSpeedHistory(StudioDataRepository data)
{
    internal const string Folder = "installation/page-speed/";
    internal const int Kept = 50;
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly Lock _gate = new();
    private StudioDataSnapshot? _parsed;
    private IReadOnlyList<PageSpeedMeasurement> _measurements = [];

    /// <summary>Newest first, or null while the data repository warms after a start.</summary>
    internal IReadOnlyList<PageSpeedMeasurement>? Read()
    {
        if (!data.Exists) return [];
        if (data.Published is not { } snapshot) return null;
        lock (_gate)
        {
            if (!ReferenceEquals(snapshot, _parsed))
            {
                _measurements = Parse(snapshot);
                _parsed = snapshot;
            }
            return _measurements;
        }
    }

    /// <summary>Commits one measurement and drops the ones beyond the last 50. Storing a deploy again changes nothing.</summary>
    internal void Save(PageSpeedMeasurement measurement)
    {
        lock (data.Gate)
        {
            var snapshot = data.Observe();
            var stored = Parse(snapshot);
            if (stored.Any(item => item.Deploy.Id == measurement.Deploy.Id)) return;
            var changes = stored.Append(measurement).OrderByDescending(item => item.Deploy.CompletedAtUtc).Skip(Kept)
                .ToDictionary(item => FilePath(item.Deploy), _ => (string?)null, StringComparer.Ordinal);
            changes[FilePath(measurement.Deploy)] = JsonSerializer.Serialize(measurement, Json) + "\n";
            data.Write(snapshot.CommitSha, changes, StudioDataAuthor.Studio, $"Record page speed of deploy {OneLine(measurement.Deploy.Id)}");
        }
    }

    /// <summary>A deploy id is free text, so the file name carries its time and a hash.</summary>
    internal static string FilePath(PageSpeedDeploy deploy) => Folder
        + deploy.CompletedAtUtc.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture) + "-"
        + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(deploy.Id)))[..12] + ".json";

    private static string OneLine(string id) => id.ReplaceLineEndings(" ");

    private static IReadOnlyList<PageSpeedMeasurement> Parse(StudioDataSnapshot snapshot) => snapshot.Files
        .Where(file => IsFile(file.Key))
        .Select(file => JsonSerializer.Deserialize<PageSpeedMeasurement>(file.Value, Json)!)
        .OrderByDescending(item => item.Deploy.CompletedAtUtc).ToArray();

    internal static bool IsFile(string path) => path.StartsWith(Folder, StringComparison.Ordinal)
        && path.EndsWith(".json", StringComparison.Ordinal);
}

/// <summary>A page speed file must be readable as a measurement and carry the name of its deploy.</summary>
internal sealed class PageSpeedDataValidator : IStudioDataValidator
{
    public bool Matches(string path) => PageSpeedHistory.IsFile(path);

    public string? Error(string path, string content)
    {
        try
        {
            var item = JsonSerializer.Deserialize<PageSpeedMeasurement>(content, PageSpeedHistory.Json);
            if (item is not { Deploy: { Id.Length: > 0, Commit: not null }, Pages: { } pages }
                || pages.Any(page => page?.Page is null || page.Values is { Largest: null }))
                return "A page speed file needs a deploy and its pages.";
            return PageSpeedHistory.FilePath(item.Deploy) == path ? null : "The page speed file name must match its deploy.";
        }
        catch (JsonException error) { return "The page speed file is not valid JSON: " + error.Message; }
    }
}
