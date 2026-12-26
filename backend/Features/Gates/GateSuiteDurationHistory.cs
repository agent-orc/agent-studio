using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentStudio.Gates;

/// <summary>
/// AGT-5342: the wall times of the last green full-check runs of each suite on
/// this host, one small JSON file per project. The full check orders its lanes
/// by the median once a suite has enough records. A missing or unreadable file
/// leaves the declared times in force.
/// </summary>
internal sealed class GateSuiteDurationHistory
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _root;

    internal GateSuiteDurationHistory()
        : this(Path.Combine(Path.GetTempPath(), "agentstudio-gate-suite-durations"))
    {
    }

    internal GateSuiteDurationHistory(string root) => _root = root;

    internal IReadOnlyDictionary<string, IReadOnlyList<double>> Read(string project)
        => Load(PathFor(project))?.ToDictionary(
               pair => pair.Key, pair => (IReadOnlyList<double>)pair.Value, StringComparer.Ordinal)
           ?? new Dictionary<string, IReadOnlyList<double>>(StringComparer.Ordinal);

    /// <summary>Appends one run per suite and keeps the last <see cref="GateFullSuiteSchedule.RecordWindow"/>.</summary>
    internal async Task RecordAsync(string project, IReadOnlyDictionary<string, double> seconds, CancellationToken ct)
    {
        if (seconds.Count == 0) return;
        var path = PathFor(project);
        try
        {
            using var exclusive = await GateSourceCacheRetention.LockAsync(path + ".lock", ct).ConfigureAwait(false);
            var stored = Load(path) ?? new Dictionary<string, List<double>>(StringComparer.Ordinal);
            foreach (var (suite, value) in seconds)
            {
                if (!double.IsFinite(value) || value < 0) continue;
                var runs = stored.TryGetValue(suite, out var existing) ? existing : stored[suite] = [];
                runs.Add(Math.Round(value, 1));
                if (runs.Count > GateFullSuiteSchedule.RecordWindow)
                    runs.RemoveRange(0, runs.Count - GateFullSuiteSchedule.RecordWindow);
            }
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(stored, Json), ct).ConfigureAwait(false);
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            SilentCatch.Note(ex, "GateSuiteDurationHistory: could not record suite durations");
        }
    }

    private string PathFor(string project)
        => Path.Combine(_root, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(project)))[..24] + ".json");

    private static Dictionary<string, List<double>>? Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var stored = JsonSerializer.Deserialize<Dictionary<string, List<double>>>(File.ReadAllText(path), Json);
            return stored is null
                ? null
                : new Dictionary<string, List<double>>(
                    stored.Where(pair => pair.Value is not null), StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            SilentCatch.Note(ex, "GateSuiteDurationHistory: unreadable suite durations; the declared times apply");
            return null;
        }
    }
}
