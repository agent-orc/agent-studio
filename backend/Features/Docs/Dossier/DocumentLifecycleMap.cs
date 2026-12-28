namespace AgentStudio.Docs;

/// <summary>One board column with its product label.</summary>
public sealed record DocumentColumn(string Id, string Label);

/// <summary>One state of a document kind, the column it belongs to, and their labels.</summary>
public sealed record DocumentStateOption(string State, string Label, string Column, string ColumnLabel);

/// <summary>A document kind, its label, and its states in board-column order.</summary>
public sealed record DocumentKindDefinition(
    string Id,
    string Label,
    IReadOnlyList<DocumentStateOption> States);

/// <summary>
/// The derived state hint for one document: what its cards, decisions and
/// review say the state should be, with a one-line reason.
/// </summary>
public sealed record DocumentStateDerivation(string State, string Label, string Column, string Reason);

/// <summary>
/// The one map of document kinds, their states, and the five board columns
/// (Owner decisions E1, E10, E14 of 07.12.2026). The backend, the Studio and
/// <c>studio-op doc</c> read the labels from here: the Studio and the CLI get
/// them through the list and detail payloads, never from a copy of their own.
///
/// A document stores its state in its own kind's vocabulary (<c>state</c>) and
/// the system status the decision, documentation and archive services read
/// (<c>status</c>). The column of a state decides the status it is stored with,
/// so a record written by an older writer that set only <c>status</c> still
/// reads as the state its kind has for that column.
/// </summary>
public static class DocumentLifecycleMap
{
    public const string Draft = "draft";
    public const string Proposed = "proposed";
    public const string InDelivery = "in-delivery";
    public const string Current = "current";
    public const string Archived = "archived";

    public static readonly IReadOnlyList<DocumentColumn> Columns =
    [
        new(Draft, "Draft"),
        new(Proposed, "Proposed"),
        new(InDelivery, "In delivery"),
        new(Current, "Current"),
        new(Archived, "Archived"),
    ];

    /// <summary>
    /// Per kind: its state for each column it has, in column order. The first state of a column
    /// is its default. A kind
    /// change is a one-line edit here. A document without a kind uses the
    /// column names as its states.
    /// </summary>
    private static readonly (string Kind, string Label, (string Column, string State)[] States)[] KindTable =
    [
        ("plan", "Plan", [(Draft, "draft"), (Proposed, "proposed"), (InDelivery, "in-delivery"), (Current, "current"), (Archived, "archived")]),
        ("decision", "Decision", [(Draft, "draft"), (Proposed, "open"), (Current, "decided"), (Current, "assumed"), (Archived, "superseded")]),
        ("research", "Research", [(Draft, "draft"), (InDelivery, "in-progress"), (Current, "published"), (Archived, "outdated")]),
        ("guide", "Guide", [(Draft, "draft"), (Current, "current"), (Archived, "archived")]),
        ("story", "Story", [(Draft, "draft"), (Proposed, "proposed"), (InDelivery, "in-delivery"), (Archived, "done")]),
        ("goal", "Goal", [(Draft, "draft"), (Proposed, "proposed"), (InDelivery, "active"), (Archived, "done")]),
    ];

    /// <summary>
    /// Where a column lands for a kind that does not have it (E14 rule 4): a
    /// story with all cards done is done, research waiting on decisions is a
    /// draft, a decision document with open cards stays decided, a guide
    /// waiting on decisions is a draft and a guide with open cards stays current.
    /// The page of a goal stays active until the goal is reached (AGT-5554).
    /// </summary>
    private static readonly Dictionary<(string Kind, string Column), string> MissingColumnStates = new()
    {
        [("story", Current)] = "done",
        [("decision", InDelivery)] = "decided",
        [("research", Proposed)] = "draft",
        [("guide", Proposed)] = "draft",
        [("guide", InDelivery)] = "current",
        [("goal", Current)] = "active",
    };

    /// <summary>The system status each column is stored with.</summary>
    private static readonly Dictionary<string, string> ColumnStatus = new(StringComparer.Ordinal)
    {
        [Draft] = "draft",
        [Proposed] = "decision-pending",
        [InDelivery] = "decided",
        [Current] = "documented",
        [Archived] = "archived",
    };

    /// <summary>
    /// A Research document that becomes a Plan or a Decision lands in the
    /// Proposed column (E14 rule 3); every other kind change keeps the column.
    /// </summary>
    private static readonly HashSet<(string From, string To)> ProposedOnKindChange =
        [("research", "plan"), ("research", "decision")];

    public static readonly IReadOnlyList<DocumentKindDefinition> Kinds = KindTable
        .Select(kind => new DocumentKindDefinition(kind.Kind, kind.Label, kind.States
            .Select(entry => Option(entry.State, entry.Column))
            .ToList()))
        .ToList();

    private static readonly IReadOnlyList<DocumentStateOption> UnsetKindStates = Columns
        .Select(column => Option(column.Id, column.Id))
        .ToList();

    public static bool IsKind(string? kind) =>
        kind != null && KindTable.Any(entry => entry.Kind == kind);

    public static string? KindLabel(string? kind) =>
        KindTable.FirstOrDefault(entry => entry.Kind == kind).Label;

    public static string ColumnLabel(string column) =>
        Columns.FirstOrDefault(entry => entry.Id == column)?.Label ?? Humanize(column);

    /// <summary>The states a kind has, in column order; the five columns for no kind.</summary>
    public static IReadOnlyList<DocumentStateOption> StatesFor(string? kind) =>
        Kinds.FirstOrDefault(entry => entry.Id == kind)?.States ?? UnsetKindStates;

    public static DocumentStateOption? Find(string? kind, string state) =>
        StatesFor(kind).FirstOrDefault(option => option.State == state);

    /// <summary>The label of a state, also for history entries in an older vocabulary.</summary>
    public static string StateLabel(string? kind, string state) =>
        Find(kind, state)?.Label ?? Humanize(state);

    /// <summary>The column a system status belongs to; null for an unknown status.</summary>
    public static string? ColumnForStatus(string status) => status switch
    {
        "draft" => Draft,
        "decision-pending" => Proposed,
        "active" or "decided" => InDelivery,
        "documented" => Current,
        "archived" => Archived,
        _ => null,
    };

    /// <summary>The kind's state for a column, or where that column lands when the kind lacks it.</summary>
    public static DocumentStateOption StateForColumn(string? kind, string column)
    {
        var own = StatesFor(kind).FirstOrDefault(option => option.Column == column);
        if (own != null) return own;
        return kind != null && MissingColumnStates.TryGetValue((kind, column), out var fallback)
            ? Find(kind, fallback)!
            : Option(column, column);
    }

    /// <summary>
    /// The stored state of a document: its <c>state</c> when the kind has it
    /// and it sits in the column of the stored status, otherwise the state the
    /// status maps to. A status written without a state (an older record, or a
    /// decision or archive write) therefore always wins over a stale state.
    /// </summary>
    public static DocumentStateOption? Resolve(string? kind, string? storedState, string status)
    {
        var statusColumn = ColumnForStatus(status);
        if (statusColumn == null) return null;
        var mapped = StateForColumn(kind, statusColumn);
        var stored = storedState == null ? null : Find(kind, storedState);
        return stored != null && stored.Column == mapped.Column ? stored : mapped;
    }

    /// <summary>
    /// The system status a state is written with. An In delivery state keeps
    /// <c>active</c> when the document already carries it.
    /// </summary>
    public static string StatusFor(DocumentStateOption state, string currentStatus) =>
        state.Column == InDelivery && currentStatus == "active" ? "active" : ColumnStatus[state.Column];

    /// <summary>The state a document lands in when its kind changes (E14 rule 3).</summary>
    public static DocumentStateOption StateAfterKindChange(string? fromKind, string toKind, DocumentStateOption current)
    {
        if (fromKind != null && ProposedOnKindChange.Contains((fromKind, toKind)))
            return StateForColumn(toKind, Proposed);
        return StateForColumn(toKind, current.Column);
    }

    /// <summary>The short hint a refused move names: the states the kind allows.</summary>
    public static string AllowedStatesHint(string? kind)
    {
        var states = string.Join(", ", StatesFor(kind).Select(option => option.State));
        return kind == null
            ? $"A document without a kind has the states {states}."
            : $"A {KindLabel(kind)} document has the states {states}.";
    }

    /// <summary>
    /// The state the facts suggest (card rule 2 and E14 rule 4). The rules are
    /// checked in this order: archived or a superseded or historical review is
    /// Archived; an open card is In delivery; a decision-pending document
    /// without cards is Proposed; cards that are all terminal are Current; a
    /// draft is Draft. When no rule applies the stored state stands. Missing
    /// card references do not count as cards.
    /// </summary>
    public static DocumentStateDerivation Derive(
        string? kind,
        DocumentStateOption stored,
        string status,
        string? reviewVerdict,
        int cardCount,
        int terminalCardCount)
    {
        var openCards = cardCount - terminalCardCount;
        var cards = $"Cards: {terminalCardCount} of {cardCount} done";
        var (column, reason) = status == "archived"
            ? (Archived, "Archived")
            : reviewVerdict is "superseded" or "historical"
            ? (Archived, $"Review verdict: {reviewVerdict}")
            : openCards > 0
            ? (InDelivery, cards)
            : status == "decision-pending" && cardCount == 0
            ? (Proposed, "Waiting for a decision; no cards yet")
            : cardCount > 0
            ? (Current, cards)
            : status == "draft"
            ? (Draft, "Draft; no cards yet")
            : ((string?)null, "No cards yet; the stored state stands");
        var state = column == null ? stored : StateForColumn(kind, column);
        return new DocumentStateDerivation(state.State, state.Label, state.Column, reason);
    }

    private static DocumentStateOption Option(string state, string column) =>
        new(state, Humanize(state), column, ColumnLabel(column));

    private static string Humanize(string value)
    {
        var words = value.Replace('-', ' ');
        return words.Length == 0 ? words : char.ToUpperInvariant(words[0]) + words[1..];
    }
}
