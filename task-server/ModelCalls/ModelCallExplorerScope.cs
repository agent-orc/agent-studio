using Microsoft.AspNetCore.Mvc;

namespace AgentStudio.TaskServer;

internal sealed record ExplorerScope(
    [FromQuery] string? Group = null, [FromQuery] string? Rank = null, [FromQuery] string? Host = null,
    [FromQuery] string? Model = null, [FromQuery] string? Level = null, [FromQuery] string? Step = null,
    [FromQuery] string? Cause = null, [FromQuery] string? Kind = null, [FromQuery] string? CardClass = null,
    [FromQuery] string? Snapshot = null, [FromQuery] long? Bucket = null, [FromQuery] bool Series = false,
    [FromQuery] string? SelectedResponse = null)
{
    internal IEnumerable<(string Key, string? Value)> Filters =>
        [("host", Host), ("model", Model), ("level", Level), ("step", Step), ("cause", Cause), ("kind", Kind),
            ("cardClass", CardClass)];

    internal bool HasDimensions => Bucket.HasValue || Filters.Any(filter => filter.Value is not null);
}
