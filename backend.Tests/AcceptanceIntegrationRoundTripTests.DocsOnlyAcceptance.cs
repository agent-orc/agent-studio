using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Contract = AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5228: a documentation-only delivery without an applicable build/test
/// gate is accepted on class <c>docs-only</c> through the operator accept path
/// and the acceptance rail; a code file keeps it with the Owner.
/// </summary>
public sealed partial class AcceptanceIntegrationRoundTripTests
{
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task DocsOnly_OperatorAcceptRecordsTheDocsOnlyClass()
    {
        var deps = DocsOnlyConceptCard("docs/concepts/acceptance.md");
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        var review = deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt!;

        // The review projection route hands this evidence to studio-op accept.
        var evidence = deps.Transitions.ReadDocsOnlyEvidence(card)!;
        Assert.True(evidence.Satisfied, evidence.Reason);
        Assert.Equal("docs-only", evidence.EvidenceClass);
        Assert.Equal(review.AttemptId, evidence.ReviewId);

        var accepted = await deps.Transitions.MoveAsync(Slug, TaskStates.Completed, _watchPath,
            cause: "operator-agent:studio-op");
        Assert.True(accepted.Status == MoveJobStatus.Success, $"{accepted.Status}: {accepted.Message}");
        var moved = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.Completed, moved.State);
        var entry = Assert.Single(deps.Timeline.ReadAll(moved.FolderPath),
            row => row.Kind == TimelineEventKinds.AcceptanceEvidenceRecorded);
        Assert.Equal("docs-only", entry.Details!["evidenceClass"]);
        Assert.Equal(review.AttemptId, entry.Details["reviewId"]);
        Assert.Equal("operator-agent:studio-op", entry.Actor);
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData("code-file")]
    [InlineData("decision")]
    [InlineData("gate-applies")]
    public void DocsOnly_ClassIsRefusedForCodeDecisionAndGatedDeliveries(string scenario)
    {
        var deps = DocsOnlyConceptCard(scenario == "code-file" ? "docs/tools/check.sh" : "docs/concepts/acceptance.md",
            kind: scenario == "decision" ? TaskKinds.Decision : null,
            buildTestGate: scenario == "gate-applies" ? ReviewBuildTestGateClasses.Passed : ReviewBuildTestGateClasses.NotApplicable);
        var evidence = deps.Transitions.ReadDocsOnlyEvidence(deps.Scanner.FindJob(Slug, _watchPath)!)!;
        Assert.False(evidence.Satisfied);
        Assert.Null(evidence.EvidenceClass);
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData("<html><body><h1>Concept</h1></body></html>", true)]
    [InlineData("<html><body><script>run()</script></body></html>", false)]
    public void DocsOnly_DocumentationPageIsReadFromTheReviewedCommit(string page, bool expected)
    {
        var deps = DocsOnlyConceptCard("docs/concepts/page.html", content: page);
        var evidence = deps.Transitions.ReadDocsOnlyEvidence(deps.Scanner.FindJob(Slug, _watchPath)!)!;
        Assert.Equal(expected, evidence.Satisfied);
        if (!expected) Assert.Contains("docs/concepts/page.html", evidence.Reason);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task DocsOnly_RailAcceptsDocumentationOnlyConceptCardWithTheDocsOnlyClass()
    {
        var deps = DocsOnlyConceptCard("docs/concepts/acceptance.md");
        var review = deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt!;
        deps.Settings.SetAcceptanceRail(Project, true, 10);

        var snapshot = await GuardedRail(deps).RunOnceAsync();

        Assert.Equal(1, snapshot.Accepted);
        var moved = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.Completed, moved.State);
        var entry = Assert.Single(deps.Timeline.ReadAll(moved.FolderPath),
            row => row.Kind == TimelineEventKinds.AcceptanceEvidenceRecorded);
        Assert.Equal("docs-only", entry.Details!["evidenceClass"]);
        Assert.Equal(review.AttemptId, entry.Details["reviewId"]);
        Assert.Equal("acceptance-rail", entry.Actor);
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData("code-file")]
    [InlineData("decision")]
    [InlineData("rail-off")]
    public async Task DocsOnly_RailKeepsCodeDecisionAndOptedOutCardsWithTheOwner(string scenario)
    {
        var deps = DocsOnlyConceptCard(scenario == "code-file" ? "docs/tools/check.sh" : "docs/concepts/acceptance.md",
            kind: scenario == "decision" ? TaskKinds.Decision : null);
        deps.Settings.SetAcceptanceRail(scenario == "rail-off" ? "Other project" : Project, true, 10);

        var snapshot = await GuardedRail(deps).RunOnceAsync();

        Assert.Equal(0, snapshot.Accepted);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        Assert.Equal(TaskStates.HumanReview, card.State);
        Assert.DoesNotContain(deps.Timeline.ReadAll(card.FolderPath),
            row => row.Kind == TimelineEventKinds.AcceptanceEvidenceRecorded);
    }

    /// <summary>
    /// A concept card whose integrated delivery changes <paramref name="path"/>,
    /// reviewed Pass by a plan without an applicable build/test gate, and
    /// integrated on a fresh merge no gate applies to.
    /// </summary>
    private Deps DocsOnlyConceptCard(string path, string? kind = null,
        string buildTestGate = ReviewBuildTestGateClasses.NotApplicable, string content = "documentation\n")
    {
        var sha = PublishDelivery(path, content);
        RunGit(_repo, "push", "-q", "origin", $"{sha}:refs/heads/develop");
        RunGit(_repo, "fetch", "-q", "origin", "develop");
        var deps = Build(sha, guarded: true, reviewedPaths: [path], mode: "concept",
            reviewVerdicts: [new Contract.ReviewVerdictDto("concept-fit", "pass", "Product",
                "The concept answers its brief.", Missing: null)]);
        var card = deps.Scanner.FindJob(Slug, _watchPath)!;
        if (kind is not null) TaskJsonFile.UpdateField(card.FolderPath, "kind", kind, NullLogger.Instance);
        var review = deps.Authority.GetTaskProjection(TaskKey).CurrentReviewAttempt!;
        ReviewVerificationStore.Write(card.FolderPath, new ReviewVerificationRecord
        {
            TaskKey = TaskKey,
            AttemptId = review.AttemptId,
            Outcome = "Pass",
            ResultSha = sha,
            BuildTestGate = buildTestGate,
            VerifiedAtUtc = VerificationFixtureAtUtc,
        });
        IntegrationVerificationStore.Write(card.FolderPath, new IntegrationVerificationRecord
        {
            State = IntegrationVerificationStates.Verified,
            Sha = sha,
            IntegrationBranch = "develop",
            DeliveryShas = [sha],
            Evidence = IntegrationVerificationEvidence.GateNotApplicable,
            Reason = "No gate applies to this documentation diff.",
        });
        deps.Scanner.InvalidateCache();
        return deps;
    }
}
