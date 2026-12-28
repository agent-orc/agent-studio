using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// The one map of document kinds, states and board columns, and the derived
/// state hint (AGT-4766, Owner decisions E2 and E14 of 07.12.2026).
/// </summary>
public sealed class DocumentLifecycleMapTests
{
    [Theory]
    [InlineData(null, "draft,proposed,in-delivery,current,archived")]
    [InlineData("plan", "draft,proposed,in-delivery,current,archived")]
    [InlineData("story", "draft,proposed,in-delivery,done")]
    [InlineData("goal", "draft,proposed,active,done")]
    [InlineData("decision", "draft,open,decided,assumed,superseded")]
    [InlineData("research", "draft,in-progress,published,outdated")]
    [InlineData("guide", "draft,current,archived")]
    public void StatesFor_ListsTheKindsStatesInColumnOrder(string? kind, string expected)
    {
        Assert.Equal(expected.Split(','), DocumentLifecycleMap.StatesFor(kind).Select(option => option.State));
    }

    [Theory]
    [InlineData("draft", "Draft")]
    [InlineData("decision-pending", "Proposed")]
    [InlineData("active", "In delivery")]
    [InlineData("decided", "In delivery")]
    [InlineData("documented", "Current")]
    [InlineData("archived", "Archived")]
    public void Resolve_LabelsTheStoredStatusOfADocumentWithoutKind(string status, string label)
    {
        var state = DocumentLifecycleMap.Resolve(null, null, status)!;

        Assert.Equal(label, state.Label);
        Assert.Equal(label, state.ColumnLabel);
    }

    [Theory]
    [InlineData("plan", "decision-pending", "proposed", "Proposed")]
    [InlineData("plan", "active", "in-delivery", "In delivery")]
    [InlineData("plan", "decided", "in-delivery", "In delivery")]
    [InlineData("plan", "documented", "current", "Current")]
    [InlineData("research", "decision-pending", "draft", "Draft")]
    [InlineData("guide", "decision-pending", "draft", "Draft")]
    [InlineData("guide", "decided", "current", "Current")]
    [InlineData("guide", "active", "current", "Current")]
    [InlineData("decision", "decided", "decided", "Current")]
    [InlineData("decision", "decision-pending", "open", "Proposed")]
    [InlineData("story", "documented", "done", "Archived")]
    [InlineData("goal", "draft", "draft", "Draft")]
    [InlineData("goal", "decision-pending", "proposed", "Proposed")]
    [InlineData("goal", "decided", "active", "In delivery")]
    [InlineData("goal", "documented", "active", "In delivery")]
    [InlineData("goal", "archived", "done", "Archived")]
    [InlineData("research", "documented", "published", "Current")]
    [InlineData("decision", "archived", "superseded", "Archived")]
    public void Resolve_MapsTheStoredStatusIntoTheKindsVocabulary(
        string kind, string status, string state, string columnLabel)
    {
        var resolved = DocumentLifecycleMap.Resolve(kind, null, status)!;

        Assert.Equal(state, resolved.State);
        Assert.Equal(columnLabel, resolved.ColumnLabel);
    }

    [Fact]
    public void Resolve_KeepsTheStoredStateWhileItSitsInTheColumnOfTheStatus()
    {
        Assert.Equal("open", DocumentLifecycleMap.Resolve("decision", "open", "decision-pending")!.State);
    }

    [Fact]
    public void Resolve_LetsAStatusWrittenWithoutAStateWinOverAStaleState()
    {
        // A decision confirm writes status decided; the plan's stored proposed is stale.
        Assert.Equal("in-delivery", DocumentLifecycleMap.Resolve("plan", "proposed", "decided")!.State);
        // A state of another kind's vocabulary is ignored.
        Assert.Equal("proposed", DocumentLifecycleMap.Resolve("plan", "open", "decision-pending")!.State);
    }

    [Fact]
    public void Resolve_ReturnsNullForAnUnknownStatus()
    {
        Assert.Null(DocumentLifecycleMap.Resolve("plan", null, "invalid"));
    }

    [Theory]
    [InlineData("plan", "proposed", "decided", "decision-pending")]
    [InlineData("plan", "in-delivery", "decision-pending", "decided")]
    [InlineData("plan", "in-delivery", "active", "active")]
    [InlineData("decision", "decided", "decision-pending", "documented")]
    [InlineData("decision", "assumed", "decision-pending", "documented")]
    [InlineData("story", "done", "decided", "archived")]
    [InlineData("goal", "draft", "decided", "draft")]
    [InlineData("goal", "proposed", "decided", "decision-pending")]
    [InlineData("goal", "active", "decision-pending", "decided")]
    [InlineData("goal", "done", "decided", "archived")]
    [InlineData("research", "draft", "decision-pending", "draft")]
    [InlineData("guide", "current", "decided", "documented")]
    public void StatusFor_WritesTheSystemStatusOfTheStatesColumn(
        string kind, string state, string currentStatus, string expected)
    {
        var option = DocumentLifecycleMap.Find(kind, state)!;

        var status = DocumentLifecycleMap.StatusFor(option, currentStatus);

        Assert.Equal(expected, status);
        Assert.Equal(state, DocumentLifecycleMap.Resolve(kind, state, status)!.State);
    }

    [Theory]
    [InlineData("research", "in-progress", "plan", "proposed")]
    [InlineData("research", "draft", "decision", "open")]
    [InlineData("plan", "current", "guide", "current")]
    [InlineData("plan", "current", "goal", "active")]
    [InlineData("plan", "in-delivery", "decision", "decided")]
    [InlineData(null, "in-delivery", "research", "in-progress")]
    public void StateAfterKindChange_MapsTheState(string? from, string state, string to, string expected)
    {
        var current = DocumentLifecycleMap.Find(from, state)!;

        Assert.Equal(expected, DocumentLifecycleMap.StateAfterKindChange(from, to, current).State);
    }

    [Fact]
    public void AllowedStatesHint_NamesTheKindsStates()
    {
        Assert.Equal("A Guide document has the states draft, current, archived.",
            DocumentLifecycleMap.AllowedStatesHint("guide"));
    }

    [Fact]
    public void The_goal_kind_has_the_same_label_and_states_in_both_maps()
    {
        var kind = DossierKinds.Kind("goal")!;

        Assert.Equal(("Goal", "Goal"), (DocumentLifecycleMap.KindLabel("goal"), kind.Label));
        Assert.Equal(DocumentLifecycleMap.StatesFor("goal").Select(option => (option.State, option.Column)),
            kind.States.Select(state => (state.State, state.Column)));
    }

    // One test per derivation rule of the card (Archived, In delivery,
    // Proposed, Current, Draft), then the per-kind landing rules of E14.

    [Theory]
    [InlineData("archived", null, "Archived")]
    [InlineData("decided", "superseded", "Review verdict: superseded")]
    [InlineData("documented", "historical", "Review verdict: historical")]
    public void Derive_ArchivedWhenArchivedOrReviewedSupersededOrHistorical(
        string status, string? verdict, string reason)
    {
        var derived = Derive(null, status, verdict, cards: 3, terminal: 1);

        Assert.Equal("archived", derived.State);
        Assert.Equal(reason, derived.Reason);
    }

    [Fact]
    public void Derive_InDeliveryWhenACardIsNotTerminal()
    {
        var derived = Derive("plan", "documented", "partially-superseded", cards: 17, terminal: 16);

        Assert.Equal("in-delivery", derived.State);
        Assert.Equal("Cards: 16 of 17 done", derived.Reason);
    }

    [Fact]
    public void Derive_ProposedWhenDecisionPendingWithoutCards()
    {
        var derived = Derive("plan", "decision-pending", null, cards: 0, terminal: 0);

        Assert.Equal("proposed", derived.State);
        Assert.Equal("Proposed", derived.Label);
    }

    [Fact]
    public void Derive_CurrentWhenEveryCardIsTerminal()
    {
        var derived = Derive("plan", "decided", null, cards: 17, terminal: 17);

        Assert.Equal("current", derived.State);
        Assert.Equal("Cards: 17 of 17 done", derived.Reason);
    }

    [Fact]
    public void Derive_DraftWhenStatusIsDraftWithoutCards()
    {
        Assert.Equal("draft", Derive("plan", "draft", null, cards: 0, terminal: 0).State);
    }

    [Fact]
    public void Derive_KeepsTheStoredStateWhenNoRuleApplies()
    {
        var derived = Derive("plan", "decided", null, cards: 0, terminal: 0);

        Assert.Equal("in-delivery", derived.State);
        Assert.Equal("No cards yet; the stored state stands", derived.Reason);
    }

    [Theory]
    [InlineData("story", "decided", 2, 2, "done")]
    [InlineData("goal", "decided", 2, 2, "active")]
    [InlineData("research", "decision-pending", 0, 0, "draft")]
    [InlineData("research", "documented", 3, 1, "in-progress")]
    [InlineData("decision", "decided", 3, 1, "decided")]
    [InlineData("guide", "decision-pending", 0, 0, "draft")]
    [InlineData("guide", "documented", 4, 2, "current")]
    [InlineData("decision", "decided", 0, 0, "decided")]
    public void Derive_LandsInTheKindsOwnState(string kind, string status, int cards, int terminal, string expected)
    {
        Assert.Equal(expected, Derive(kind, status, null, cards, terminal).State);
    }

    private static DocumentStateDerivation Derive(
        string? kind, string status, string? verdict, int cards, int terminal) =>
        DocumentLifecycleMap.Derive(
            kind,
            DocumentLifecycleMap.Resolve(kind, null, status)!,
            status,
            verdict,
            cards,
            terminal);
}
