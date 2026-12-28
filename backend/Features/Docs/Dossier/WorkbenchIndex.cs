namespace AgentStudio.Docs;

/// <summary>
/// One Dossier of <c>GET /api/workbenches?view=index</c>: what a page needs to
/// name and link it, to count it by board column, and to list its open decisions.
/// </summary>
public sealed record WorkbenchIndexItem(string ProjectName, string Id, string? Key, string Title, string Status,
    string? StateLabel, string? Column, string? Phase, string Pattern, bool Valid, string EntryPath,
    DateTime UpdatedAtUtc, int OpenDecisionCount);

/// <summary>
/// The answer of <c>GET /api/workbenches?view=index</c> (AGT-5641). It is a
/// projection of the full overview, so names, order and counts are the same.
/// </summary>
public sealed record WorkbenchIndexResponse(int Count, IReadOnlyList<WorkbenchIndexItem> Items)
{
    public static WorkbenchIndexResponse From(WorkbenchOverview overview) => new(overview.Count,
        overview.Items.Select(row => new WorkbenchIndexItem(row.ProjectName, row.Workbench.Id, row.Workbench.Key,
            row.Workbench.Title, row.Workbench.Status, row.Workbench.StateLabel, row.Workbench.Column,
            row.Workbench.Phase, row.Workbench.Pattern, row.Workbench.Valid, row.Workbench.EntryPath,
            row.Workbench.UpdatedAtUtc, row.Workbench.OpenDecisionCount)).ToArray());
}
