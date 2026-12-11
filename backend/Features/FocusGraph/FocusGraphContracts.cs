using Microsoft.AspNetCore.Mvc;

namespace AgentStudio.FocusGraph;

internal sealed class FocusGraphQuery
{
    [FromQuery] public string? Focus { get; init; }
    [FromQuery] public int? Depth { get; init; }
    [FromQuery] public int? Budget { get; init; }
    [FromQuery] public string? Types { get; init; }
    [FromQuery] public string? Kind { get; init; }
    [FromQuery] public string? Area { get; init; }
    [FromQuery] public string? State { get; init; }
    [FromQuery] public string? Owner { get; init; }
    [FromQuery] public DateOnly? From { get; init; }
    [FromQuery] public DateOnly? Until { get; init; }
    [FromQuery] public string? Metric { get; init; }
    [FromQuery] public int? Expand { get; init; }
    [FromQuery] public int? Page { get; init; }

    [FromQuery] public string? Relations { get; init; }
    [FromQuery] public bool? Lineage { get; init; }

    [FromQuery] public bool? Mentions { get; init; }
    [FromQuery] public string? Q { get; init; }

    internal const int MaximumBudget = 120;
    internal int RingCount => Depth ?? 2;
    internal int NodeBudget => Budget ?? MaximumBudget;
    internal string SizeBy => Metric ?? "none";

    internal bool IsValid =>
        RingCount is >= 1 and <= 3 && NodeBudget is >= 1 and <= MaximumBudget
        && (Expand is null || Expand >= 1 && Expand <= RingCount)
        && Page is null or (>= 0 and <= 10000)
        && (Page is null || Expand is not null)
        && (From is null || Until is null || From <= Until)
        && SizeBy is "none" or "tokens" or "duration" or "cost"
        && (Focus?.Length ?? 0) <= 512 && (Types?.Length ?? 0) <= 160
        && (Relations?.Length ?? 0) <= 512 && (Q?.Length ?? 0) <= 160;
}

internal sealed record GraphNode(string Id, string Type, string Title, string? Key = null,
    string? State = null, string? StateLabel = null, string? Kind = null, string? Owner = null,
    string[]? Areas = null, DateTime? Activity = null, string? Open = null, string? Section = null,
    int Ring = 0, decimal? Value = null, bool Partial = false, int HiddenCards = 0, int? NextPage = null, int? Rank = null, string? Health = null,
    int? CompletedCards = null, int? TotalCards = null, string? ReportTeamMember = null, string? PlanGroup = null,
    int? PlannedCards = null, int? OpenDecisions = null, int? AssumedDecisions = null, string? PlannedKey = null)
{
    internal string? StateScope => Type switch
    {
        "outcome" or "guardrail" => "goal",
        "document" => "document",
        "card" => "card",
        _ => null,
    };
}

internal sealed record GraphLineageStep(GraphNode Node, IReadOnlyList<GraphNode> Alternatives);
internal sealed record GraphEdge(string From, string To, string Label);
internal sealed record GraphOption(string Value, string Label);
internal sealed record GraphFacets(IReadOnlyList<GraphOption> Kinds, IReadOnlyList<GraphOption> Areas,
    IReadOnlyList<GraphOption> States, IReadOnlyList<GraphOption> Owners);
internal sealed record GraphMetric(string Name, long? FromMs = null, long? UntilMs = null);
internal sealed record GraphNeighbourhood(string Project, string? Focus, IReadOnlyList<GraphNode> Nodes,
    IReadOnlyList<GraphEdge> Edges, GraphFacets Facets, GraphMetric Metric, int Budget, bool BudgetExceeded,
    bool HasRelations, IReadOnlyList<GraphLineageStep>? Lineage = null);
