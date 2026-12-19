using AgentStudio.Concept;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Operator;
using AgentStudio.Runner;
using AgentStudio.Tasks;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5018 (owner decision E3): a delivered concept card with open decisions or a
/// concept review result waits in Human review with a concept review marker and
/// appears under Concept review on the decision desk. It never becomes Escalated
/// for that; a run without a delivery still escalates.
/// </summary>
public sealed class ConceptReviewLaneTests : IDisposable
{
    private static readonly DateTime At = new(2026, 12, 13, 9, 0, 0, DateTimeKind.Utc);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "concept-review-lane-" + Guid.NewGuid().ToString("N"));

    public ConceptReviewLaneTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData("needsinput", true, true, TaskStates.AutoReview)]
    [InlineData("NeedsInput", true, true, TaskStates.AutoReview)]
    [InlineData("done", true, true, TaskStates.AutoReview)]
    [InlineData("needsinput", true, false, TaskStates.Escalated)]
    [InlineData("needsinput", false, true, TaskStates.Escalated)]
    [InlineData("blocked", true, true, TaskStates.Escalated)]
    [InlineData("unknown", true, true, TaskStates.Escalated)]
    public void A_delivered_concept_that_asks_for_input_completes_like_done(
        string reported, bool concept, bool delivered, string lane)
    {
        var outcome = MonolithTransitionAdapter.TransitionDecisionPolicyConceptCompletionOutcome(
            reported.ToLowerInvariant(), concept, delivered);
        Assert.Equal(lane, TransitionDecisionPolicy.CompletionLane(outcome, providerRejected: false));
    }

    [Fact]
    public void A_concept_review_with_gaps_writes_the_concept_review_marker_with_its_findings()
    {
        var card = Card(TaskStates.AutoReview);
        var review = new ConceptWorkbenchReview(false, "export", "docs/export", null,
            ["workbench.json summary is required."]);

        ConceptSightReviewHandoff.Record(null, null, null, card, review, Placement());

        var marker = SteerPendingMarker.TryRead(card.FolderPath);
        Assert.Equal(SteerPendingKinds.ConceptSightReview, marker?.Kind);
        Assert.Equal(ConceptSightReviewHandoff.ReviewGapsQuestion(review), marker?.Question);
        Assert.Contains("workbench.json summary is required.", marker?.Question);
    }

    [Fact]
    public void A_review_that_never_read_the_dossier_leaves_no_concept_review_marker()
    {
        var card = Card(TaskStates.AutoReview);
        var review = new ConceptWorkbenchReview(false, null, "docs/export", null,
            ["Project repository is unavailable for concept review."]);

        ConceptSightReviewHandoff.Record(null, null, null, card, review, Placement(), awaitReviewWithGaps: false);

        Assert.Null(SteerPendingMarker.TryRead(card.FolderPath));
    }

    [Fact]
    public void The_scanner_marks_a_concept_in_human_review_with_its_sight_review_question()
    {
        var card = Card(TaskStates.HumanReview);
        SteerPendingMarker.Write(card.FolderPath, new SteerPendingRecord
        {
            WaitStartedAt = At,
            Kind = SteerPendingKinds.ConceptSightReview,
            Question = ConceptSightReviewHandoff.SightReviewQuestion,
        });

        var marker = TaskScannerService.ReadConceptReview(card.FolderPath, TaskStates.HumanReview, TaskModes.Concept);

        Assert.NotNull(marker);
        Assert.Equal(ConceptSightReviewHandoff.SightReviewQuestion, marker.Question);
        Assert.Equal(At, marker.Since);
    }

    [Fact]
    public void Every_concept_in_human_review_carries_the_marker_and_no_other_card_does()
    {
        var folder = Card(TaskStates.HumanReview).FolderPath;

        Assert.Equal(new ConceptReviewMarker(null, null),
            TaskScannerService.ReadConceptReview(folder, TaskStates.HumanReview, TaskModes.Concept));
        Assert.Null(TaskScannerService.ReadConceptReview(folder, TaskStates.HumanReview, TaskModes.Coding));
        Assert.Null(TaskScannerService.ReadConceptReview(folder, TaskStates.HumanReview, null));
        Assert.Null(TaskScannerService.ReadConceptReview(folder, TaskStates.Escalated, TaskModes.Concept));
        Assert.Null(TaskScannerService.ReadConceptReview(folder, TaskStates.Completed, TaskModes.Concept));
    }

    [Fact]
    public void The_decision_desk_lists_a_waiting_concept_under_concept_review()
    {
        var concept = Card(TaskStates.HumanReview, "C-1") with { Mode = TaskModes.Concept, ConceptReview = new(null, null) };
        var coding = Card(TaskStates.HumanReview, "C-2");
        OperatorDecisionFact[] facts = [Fact("C-1"), Fact("C-2")];
        var board = new OperatorAttentionBoard([concept, coding], _ => null, _ => null);

        var items = OperatorAttention.Project(facts, OperatorDecisionReader.Everything, board: board).Items;

        Assert.True(Assert.Single(items, item => item.CardKey == "C-1").ConceptReview);
        Assert.False(Assert.Single(items, item => item.CardKey == "C-2").ConceptReview);
        Assert.All(items, item => Assert.True(item.IsDecision));
    }

    [Fact]
    public void A_waiting_concept_reads_as_a_concept_review_in_the_decision_stream()
    {
        var concept = Card(TaskStates.HumanReview, "C-1") with
        {
            Mode = TaskModes.Concept, ConceptReview = new(null, null), EnteredLaneAt = At,
        };

        var fact = Assert.Single(OperatorDecisionFacts.FromTasks([concept], _ => null),
            candidate => candidate.Type == OperatorDecisionTypes.HumanReviewReady);

        Assert.StartsWith("Waits for its concept review", fact.Reason);
    }

    private static OperatorDecisionFact Fact(string card)
        => new(OperatorDecisionTypes.HumanReviewReady, $"{OperatorDecisionTypes.HumanReviewReady}|alpha|{card}",
            "alpha", card, $"{card} needs review.", At, []);

    private TaskInfo Card(string state, string key = "C-1")
    {
        var folder = Path.Combine(_root, key + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return new TaskInfo
        {
            Id = key, Key = key, ProjectName = "alpha", State = state, FolderPath = folder,
            CreatedAt = At, EnteredLaneAt = At,
        };
    }

    private static ConceptWorkbenchRecord Placement() => new()
    {
        RepoRelativeDirectory = "docs/export",
        RepoRelativeEntrypoint = "docs/export/index.html",
        Title = "Export retention",
        PublishedAt = At,
    };
}
