using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentStudio.Gates;

/// <summary>
/// AGT-5342: the wall times of green full-check suite steps on this gate
/// host, one small file per project keyed by suite id. The full check plans
/// its lanes from the median once a suite has enough records
/// (<see cref="GateFullSuiteSchedule.SuiteWeight"/>). The gate workers of one
/// host share the files under a cross-process lock. A missing or unreadable
/// file only costs the estimate: the declared times apply until it refills.
/// </summary>
internal sealed class GateSuiteDurationHistory(string root)
{
    /// <summary>Recent green runs kept per suite.</summary>
    internal const int HistoryLength = 10;

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<double>> Empty =
        new Dictionary<string, IReadOnlyList<double>>(StringComparer.Ordinal);

    internal IReadOnlyDictionary<string, IReadOnlyList<double>> Read(string project)
    {
        var stored = Load(PathFor(project));
        return stored is null
            ? Empty
            : stored.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<double>)pair.Value, StringComparer.Ordinal);
    }

    internal async Task RecordAsync(string project, string suiteId, TimeSpan duration, CancellationToken ct)
    {
        if (duration < TimeSpan.Zero || string.IsNullOrWhiteSpace(suiteId)) return;
        var path = PathFor(project);
        try
        {
            using var exclusive = await GateSourceCacheRetention.LockAsync(path + ".lock", ct).ConfigureAwait(false);
            var all = Load(path) ?? new Dictionary<string, List<double>>(StringComparer.Ordinal);
            if (!all.TryGetValue(suiteId, out var seconds)) all[suiteId] = seconds = [];
            seconds.Add(Math.Round(duration.TotalSeconds, 1));
            if (seconds.Count > HistoryLength) seconds.RemoveRange(0, seconds.Count - HistoryLength);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(all), ct).ConfigureAwait(false);
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SilentCatch.Note(ex, "GateSuiteDurationHistory: suite duration not recorded");
        }
    }

    private string PathFor(string project)
        => Path.Combine(root, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(project)))[..24] + ".json");

    private static Dictionary<string, List<double>>? Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var read = JsonSerializer.Deserialize<Dictionary<string, List<double>>>(File.ReadAllText(path));
            return read?.ToDictionary(
                pair => pair.Key,
                pair => (pair.Value ?? []).Where(value => double.IsFinite(value) && value >= 0).TakeLast(HistoryLength).ToList(),
                StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            SilentCatch.Note(ex, "GateSuiteDurationHistory: unreadable history; the declared suite times apply");
            return null;
        }
    }
}
