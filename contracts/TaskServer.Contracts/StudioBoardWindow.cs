using System.Globalization;
using System.Text.Json.Serialization;

namespace AgentStudio.TaskServer.Contracts;

/// <summary>The paging rules shared by the Studio board hosts.</summary>
public sealed class StudioBoardWindow
{
    public const int InitialLimit = 20;
    public const int OpenLaneThreshold = 100;
    public const int PageSize = 50;
    private readonly Dictionary<string, int> _pages = new(StringComparer.Ordinal);

    public static bool TryParse(string? expand, IEnumerable<string> lanes, out StudioBoardWindow window)
    {
        window = new();
        if (string.IsNullOrEmpty(expand)) return true;
        var allowed = lanes.ToHashSet(StringComparer.Ordinal);
        foreach (var entry in expand.Split(','))
        {
            var parts = entry.Split(':', 2);
            if (parts.Length != 2 || !allowed.Contains(parts[0])
                || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var pages)
                || pages < 1 || pages > (int.MaxValue - InitialLimit) / PageSize
                || !window._pages.TryAdd(parts[0], pages)) return false;
        }
        return true;
    }

    public int Limit(string lane, int total, bool done)
        => done || total > OpenLaneThreshold
            ? InitialLimit + PageSize * _pages.GetValueOrDefault(lane)
            : total;

    public override string ToString()
        => string.Join(',', _pages.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => FormattableString.Invariant($"{pair.Key}:{pair.Value}")));
}


public sealed record StudioBoardCardReference(string ProjectName, string Key, DateTime EnteredLaneAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Phase = null)
{
    [JsonIgnore]
    public string Identity => $"{ProjectName}::{Key}";
}
