using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentStudio.Docs;

/// <summary>One board column of the Dossier map.</summary>
public sealed record DossierColumn(string Id, string Label);

/// <summary>A develop status and the column it belongs to when a Dossier has no stored per-kind state.</summary>
public sealed record DossierStatusColumn(string Status, string Column);

/// <summary>One state of a kind: its column and the develop status stored beside it.</summary>
public sealed record DossierKindState(string State, string Column, string Status);

public sealed record DossierKind(string Id, string Label, IReadOnlyList<DossierKindState> States);

/// <summary>The state a kind change lands in when the column rule does not decide it (E14).</summary>
public sealed record DossierKindChange(string From, string To, string State);

/// <summary>The whole map as <c>GET /api/dossiers/kinds</c> serves it.</summary>
public sealed record DossierKindMap(
    int SchemaVersion,
    IReadOnlyList<DossierColumn> Columns,
    IReadOnlyList<DossierStatusColumn> Statuses,
    IReadOnlyList<DossierKind> Kinds,
    IReadOnlyList<DossierKindChange> KindChanges);

/// <summary>
/// The one map of Dossier kinds, their states and the five board columns
/// (Owner decisions E10 and E14, AGT-4761). It lives in
/// <c>backend/Policies/dossier-kinds.v1.json</c>; changing a kind or a state is
/// a change of that file only. Each kind keeps its own state names; the board
/// column is always derived from the map, never stored. The develop
/// <c>status</c> field stays the stored lifecycle the existing Studio list
/// reads, so every per-kind state names the status written beside it.
/// </summary>
public static class DossierKinds
{
    private const string ResourceName = "Policies.dossier-kinds.v1.json";

    /// <summary>The develop statuses a Dossier without a kind moves between.</summary>
    public static readonly IReadOnlyList<string> Statuses =
        ["draft", "decision-pending", "decided", "active", "documented", "archived"];

    public static DossierKindMap Map { get; } = Load();

    public static IReadOnlyList<string> KindIds { get; } = Map.Kinds.Select(kind => kind.Id).ToArray();

    public static bool IsKind(string? kind) => kind is not null && Map.Kinds.Any(item => item.Id == kind);

    public static DossierKind? Kind(string? kind) => Map.Kinds.FirstOrDefault(item => item.Id == kind);

    public static IReadOnlyList<string> StatesOf(string kind) =>
        Kind(kind)?.States.Select(state => state.State).ToArray() ?? [];

    public static DossierKindState? State(string? kind, string? state) =>
        Kind(kind)?.States.FirstOrDefault(item => item.State == state);

    /// <summary>The column of a develop status, or null for an unknown or invalid one.</summary>
    public static string? ColumnOfStatus(string? status) =>
        Map.Statuses.FirstOrDefault(item => item.Status == status)?.Column;

    /// <summary>
    /// The board column of a catalogued Dossier: its stored per-kind state
    /// when the kind has that state, otherwise its develop status.
    /// </summary>
    public static string? Column(string? kind, string? state, string status) =>
        State(kind, state)?.Column ?? ColumnOfStatus(status);

    /// <summary>
    /// The state of <paramref name="kind"/> a Dossier with this develop status
    /// stands in: the kind's first state in the status's column, or null when
    /// the kind has no state there.
    /// </summary>
    public static string? StateForStatus(string kind, string status)
    {
        var column = ColumnOfStatus(status);
        return Kind(kind)?.States.FirstOrDefault(item => item.Column == column)?.State;
    }

    /// <summary>The column a Draft stands in; a Dossier there is not yet published.</summary>
    public const string DraftColumn = "draft";

    /// <summary>
    /// Where publishing a Draft moves it (CH-8): the kind's first state after
    /// the draft column, or the status <c>documented</c> for a Dossier without
    /// a kind. The value is a valid <c>to</c> of the move route.
    /// </summary>
    public static string PublishTarget(string? kind) =>
        Kind(kind)?.States.FirstOrDefault(item => item.Column != DraftColumn)?.State ?? "documented";

    /// <summary>
    /// The state a kind change lands in (E14): a draft stays a draft, an
    /// explicit rule of the map wins (Research becomes a Plan in proposed or a
    /// Decision in open), otherwise the new kind's state in the same column.
    /// Null when the new kind has no state in that column.
    /// </summary>
    public static string? StateAfterKindChange(string? fromKind, string? fromState, string status, string toKind)
    {
        var column = Column(fromKind, fromState, status);
        if (column == "draft") return "draft";
        var rule = Map.KindChanges.FirstOrDefault(item => item.From == fromKind && item.To == toKind);
        if (rule is not null && column != "archived") return rule.State;
        return Kind(toKind)?.States.FirstOrDefault(item => item.Column == column)?.State;
    }

    private static DossierKindMap Load()
    {
        using var stream = typeof(DossierKinds).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource {ResourceName} is missing.");
        var map = JsonSerializer.Deserialize<DossierKindMap>(stream, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
        }) ?? throw new InvalidOperationException($"{ResourceName} is empty.");
        var columns = map.Columns.Select(column => column.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var kind in map.Kinds)
        foreach (var state in kind.States)
        {
            if (!columns.Contains(state.Column))
                throw new InvalidOperationException($"{ResourceName}: {kind.Id}/{state.State} names unknown column {state.Column}.");
            if (!Statuses.Contains(state.Status))
                throw new InvalidOperationException($"{ResourceName}: {kind.Id}/{state.State} names unknown status {state.Status}.");
        }
        if (map.Statuses.Any(item => !columns.Contains(item.Column)))
            throw new InvalidOperationException($"{ResourceName}: a status names an unknown column.");
        return map;
    }
}
