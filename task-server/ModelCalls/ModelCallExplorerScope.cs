using Microsoft.AspNetCore.Mvc;

namespace AgentStudio.TaskServer;

internal sealed record ExplorerScope
{
    [FromQuery] public string? Group { get; init; }
    [FromQuery] public string? Rank { get; init; }
    [FromQuery] public string? Host { get; init; }
    [FromQuery] public string? Model { get; init; }
    [FromQuery] public string? Level { get; init; }
    [FromQuery] public string? Step { get; init; }
    [FromQuery] public string? Cause { get; init; }
    [FromQuery] public string? Kind { get; init; }
    [FromQuery] public string? CardClass { get; init; }
    [FromQuery] public string? Snapshot { get; init; }
    [FromQuery] public long? Bucket { get; init; }
    [FromQuery] public bool? Series { get; init; }
    [FromQuery] public string? SelectedResponse { get; init; }

    internal IEnumerable<(string Key, string? Value)> Filters =>
        [("host", Host), ("model", Model), ("level", Level), ("step", Step), ("cause", Cause), ("kind", Kind),
            ("cardClass", CardClass)];

    internal bool HasDimensions => Bucket.HasValue || Filters.Any(filter => filter.Value is not null);
}
