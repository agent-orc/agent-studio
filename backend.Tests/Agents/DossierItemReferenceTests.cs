using AgentStudio.Docs;
using AgentStudio.Pipeline;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-4756: the resolver behind slice and decision links in card text.</summary>
public sealed class DossierItemReferenceTests
{
    private static readonly DateTime Epoch = new(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc);
    private const string Project = "Agent Studio";

    [Fact]
    public void Index_MapsPrefixToDossierAndSliceToItsCard()
    {
        var dossier = Dossier("operator-elevated-session", "AGT-W3466", "ES-1", "ES-2", "ES-3");
        var card = Task("AGT-4019", "Terminal sign-in") with
        {
            Dossier = new TaskDossier { Path = dossier.EntryPath, ImplementationIndex = 2 },
        };

        var index = Build([dossier], [card]);

        Assert.Equal("operator-elevated-session", index.Prefixes["ES"]);
        var entry = Assert.Single(index.Dossiers);
        Assert.Equal(["ES"], entry.Prefixes);
        Assert.Equal(["ES-1", "ES-2", "ES-3"], entry.Slices.Select(slice => slice.Id));
        Assert.Null(entry.Slices[0].Card);
        var linked = entry.Slices[2].Card;
        Assert.NotNull(linked);
        Assert.Equal("AGT-4019", linked.Key);
        Assert.Equal(card.Id, linked.Id);
        Assert.Equal(card.WatchPath, linked.WatchPath);
    }

    [Fact]
    public void Index_FindsSliceCardsThroughThePromotionLedger()
    {
        var dossier = Dossier("one", "AGT-W1", "SM-1", "SM-2") with { SourceTaskKeys = ["AGT-1"] };
        var source = Task("AGT-1", "Concept");
        var promoted = Task("AGT-2", "Second slice");
        var spawn = new SpawnedTaskRecord
        {
            TargetJobId = promoted.Id, TargetKey = promoted.Key,
            Reason = $"concept-promotion:{dossier.EntryPath}:1",
        };

        var index = DossierItemReferenceIndexBuilder.Build(Project, [dossier], [source, promoted],
            task => task.Key == "AGT-1" ? [spawn] : [], []);

        Assert.Equal("AGT-2", index.Dossiers[0].Slices[1].Card?.Key);
    }

    [Fact]
    public void Index_LeavesAmbiguousAndCardKeyPrefixesUnmapped()
    {
        var first = Dossier("first", "AGT-W1", "SM-1", "OA-1");
        var second = Dossier("second", "AGT-W2", "SM-1");
        var cardPrefix = Dossier("third", "AGT-W3", "TE-1");

        var index = DossierItemReferenceIndexBuilder.Build(Project, [first, second, cardPrefix], [],
            _ => [], ["te"]);

        Assert.Equal(["SM"], index.AmbiguousPrefixes);
        Assert.False(index.Prefixes.ContainsKey("SM"));
        Assert.False(index.Prefixes.ContainsKey("TE"));
        Assert.False(index.Prefixes.ContainsKey("XX"));
        Assert.Equal("first", index.Prefixes["OA"]);
        Assert.Empty(index.Dossiers.Single(item => item.Id == "third").Prefixes);
    }

    [Fact]
    public void Index_PrefersTheCurrentDossierOverHistory()
    {
        var archived = Dossier("old", "AGT-W1", "ED-1") with { Status = "archived" };
        var current = Dossier("new", "AGT-W2", "ED-1");
        var historyOnly = Dossier("older", "AGT-W3", "OL-1") with { Status = "documented" };

        var index = Build([archived, current, historyOnly], []);

        Assert.Equal("new", index.Prefixes["ED"]);
        Assert.Equal("older", index.Prefixes["OL"]);
        Assert.Empty(index.AmbiguousPrefixes);
    }

    [Fact]
    public void CardKeyPrefix_ReadsTheLettersOfACardKey()
    {
        Assert.Equal("AGT", DossierItemReferenceIndexBuilder.KeyPrefix("AGT-4019"));
        Assert.Null(DossierItemReferenceIndexBuilder.KeyPrefix("AGT-W3466"));
        Assert.Null(DossierItemReferenceIndexBuilder.KeyPrefix(null));
    }

    [Fact]
    public void Decisions_ReadHeadingCodesAnchorsAndRecommendations()
    {
        const string html = """
            <section id="open-decisions">
            <div class="decision" id="d12"><h3>ES-D12 · Operator-role API tokens</h3>
              <p>Options: A stop issuing; B keep both.</p><p><b>Recommend A.</b> It removes the bearer.</p></div>
            <div class="decision superseded" id="d13"><h3>ES-D13 · Direct edits</h3><p><b>Recommend B.</b></p></div>
            <article id="decision-FO-D1"><h3>FO-D1 · Role</h3></article>
            <div class="decision" id="d2" data-decision-id="SM-D2"><h3>D2 · Tier</h3></div>
            <div class="decision" id="d7"><h3>D7 · Unprefixed</h3><p>Recommendation: C</p></div>
            <article class="catalogue" id="case-RD1"><h4>RD1 · Not a decision</h4></article>
            <p id="d9-note">Note without a decision code in a heading.</p>
            </section>
            """;

        var decisions = DossierDecisionReferenceReader.Read(html, Dossier("es", "AGT-W3466") with { Status = "decided" });

        var d12 = decisions.Single(item => item.Code == "ES-D12");
        Assert.Equal(("ES", 12, "d12"), (d12.Prefix, d12.Number, d12.Anchor));
        Assert.Equal("ES-D12 · Operator-role API tokens", d12.Label);
        Assert.Equal(("Option A", "recommendation", "decided"), (d12.ChosenOption, d12.ChosenBy, d12.Status));
        Assert.Equal("superseded", decisions.Single(item => item.Code == "ES-D13").Status);
        Assert.Equal("decision-FO-D1", decisions.Single(item => item.Code == "FO-D1").Anchor);
        Assert.Equal("d2", decisions.Single(item => item.Code == "SM-D2").Anchor);
        var d7 = decisions.Single(item => item.Code == "D7");
        Assert.Null(d7.Prefix);
        Assert.Equal("Option C", d7.ChosenOption);
        Assert.Equal("D9", decisions.Single(item => item.Number == 9).Code);
        Assert.DoesNotContain(decisions, item => item.Label.Contains("Not a decision"));
    }

    [Fact]
    public void Decisions_PreferTheOperatorPickOverTheRecommendation()
    {
        const string html = """
            <div class="decision" data-decision-id="ep-bestand" data-decision-kind="single" data-decision-label="EP-D1 Bestehende Epics">
              <label data-option-id="a" data-option-label="A · Keep (recommended)"><input type="radio" checked></label>
              <label data-option-id="b" data-option-label="B · Migrate"><input type="radio"></label>
            </div>
            <div class="decision" id="d1-test-placement" data-decision-id="d1-test-placement" data-decision-status="decided"
                 data-selected-option-id="t-b" data-decision-label="D1 Test placement">
              <label data-option-id="t-b" data-option-label="T-B · Affected tests per card"></label>
            </div>
            """;
        var dossier = Dossier("ep", "AGT-W9") with
        {
            Status = "decision-pending",
            RecordedResponses = [new WorkbenchDecisionResponse
            {
                DecisionId = "ep-bestand", Kind = "single", SelectedOptionIds = ["b"],
            }],
        };

        var decisions = DossierDecisionReferenceReader.Read(html, dossier);

        var epics = decisions.Single(item => item.Code == "EP-D1");
        Assert.Equal(("B · Migrate", "operator", "decided"), (epics.ChosenOption, epics.ChosenBy, epics.Status));
        Assert.Null(epics.Anchor);
        var placement = decisions.Single(item => item.Code == "D1");
        Assert.Equal(("T-B · Affected tests per card", "document", "decided"),
            (placement.ChosenOption, placement.ChosenBy, placement.Status));
    }

    [Fact]
    public void Decisions_WithoutAChoiceInAnOpenDossierStayOpen()
    {
        var decisions = DossierDecisionReferenceReader.Read(
            """<div class="decision" id="d3"><h3>NV-D3 · Order</h3><p>Options: A or B.</p></div>""",
            Dossier("nv", "AGT-W5") with { Status = "decision-pending" });

        var decision = Assert.Single(decisions);
        Assert.Equal(("open", null, null), (decision.Status, decision.ChosenOption, decision.ChosenBy));
    }

    private static DossierItemReferenceIndex Build(IReadOnlyList<WorkbenchListItem> dossiers, IReadOnlyList<TaskInfo> tasks)
        => DossierItemReferenceIndexBuilder.Build(Project, dossiers, tasks, _ => [], ["AGT"]);

    private static TaskInfo Task(string key, string title) => new()
    {
        Id = key.ToLowerInvariant(), TaskKey = key, Key = key, Title = title,
        ProjectName = Project, State = TaskStates.Backlog, CreatedAt = Epoch,
        WatchPath = "/workspace/agent-studio",
    };

    private static WorkbenchListItem Dossier(string id, string key, params string[] sliceIds) =>
        new(id, $"Dossier {id}", "", "decided", "decision-ready", Epoch, $"docs/{id}/index.html", true, null, [])
        {
            Key = key,
            ImplementationTasks = sliceIds
                .Select(slice => new ConceptImplementationTask { Id = slice, Title = $"Slice {slice}" })
                .ToList(),
        };
}
