using AgentStudio.OrchestrationDecisions;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-4691: remote review settlement and the completion content gate share
/// one definition of a content verdict. A review that planned a content aspect
/// and returned no verdict for it does not settle Pass.
/// </summary>
public sealed class ContentVerdictSettlementTests
{
    private const string Brief = "brief-v2";

    [Fact]
    public void Agt4665_shape_without_requirement_fit_verdict_settles_as_review_infrastructure()
    {
        var plan = Plan("requirement-fit", "code-quality", "documentation-impact", "tests-and-evidence");

        var settled = ReviewMeasurementPolicy.NormalizeReport(Report("Pass", Agt4665Verdicts()), plan);

        Assert.Equal(ReviewOutcomeKinds.ReviewInfra, settled.Outcome);
        Assert.Equal(ContentVerdictPolicy.MissingClassification, settled.FailureClassification);
        Assert.Contains("requirement-fit", settled.Summary, StringComparison.Ordinal);
        Assert.Contains("build-tests, lint, code-quality, documentation-impact", settled.Summary, StringComparison.Ordinal);
        // Normalization is applied again on replay; it must stay stable.
        var replayed = ReviewMeasurementPolicy.NormalizeReport(settled, plan);
        Assert.Equal((settled.Outcome, settled.FailureClassification, settled.Summary),
            (replayed.Outcome, replayed.FailureClassification, replayed.Summary));
    }

    [Fact]
    public void Concept_plan_without_concept_fit_verdict_also_settles_as_review_infrastructure()
    {
        var settled = ReviewMeasurementPolicy.NormalizeReport(
            Report("Pass", [new("build-tests", "pass", "Verified", "ok")]), Plan("concept-fit"));

        Assert.Equal(ReviewOutcomeKinds.ReviewInfra, settled.Outcome);
        Assert.Contains("concept-fit", settled.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void Skipped_content_aspect_with_recorded_reason_settles_as_today()
    {
        var withoutCommand = Plan("code-quality", "documentation-impact") with
        {
            SkippedAspects = [new ReviewSkippedAspectDto("requirement-fit", "test-only follow-up")],
        };
        var withCommand = Plan("requirement-fit", "code-quality", "documentation-impact") with
        {
            SkippedAspects = [new ReviewSkippedAspectDto("requirement-fit", "optional check unavailable")],
        };

        Assert.Equal("Pass", ReviewMeasurementPolicy.NormalizeReport(Report("Pass", Agt4665Verdicts()), withoutCommand).Outcome);
        Assert.Equal("Pass", ReviewMeasurementPolicy.NormalizeReport(Report("Pass", Agt4665Verdicts()), withCommand).Outcome);
    }

    [Fact]
    public void Carried_content_verdict_removes_the_command_and_is_not_required_again()
    {
        // ApplyEquivalentDeliveryReview drops the carried aspect's command but
        // keeps it in RequiredAspects; the carried verdict is the evidence.
        var plan = Plan("code-quality", "documentation-impact") with
        {
            RequiredAspects = ["requirement-fit", "code-quality", "documentation-impact"],
            CarriedVerdicts = [new ReviewVerdictDto("requirement-fit", "pass", "carried-over", "ok")],
        };

        Assert.Equal("Pass", ReviewMeasurementPolicy.NormalizeReport(Report("Pass", Agt4665Verdicts()), plan).Outcome);
    }

    [Theory]
    [InlineData("pass")]
    [InlineData("concerns")]
    public void Report_with_content_verdict_keeps_its_outcome(string status)
    {
        var verdicts = Agt4665Verdicts()
            .Append(new ReviewVerdictDto("requirement-fit", status, "RemoteAspectVerdict", "Checked."))
            .ToArray();

        var settled = ReviewMeasurementPolicy.NormalizeReport(Report("Pass", verdicts),
            Plan("requirement-fit", "code-quality", "documentation-impact"));

        Assert.Equal("Pass", settled.Outcome);
        Assert.NotEqual(ContentVerdictPolicy.MissingClassification, settled.FailureClassification);
    }

    [Theory]
    [InlineData("ProductFailure")]
    [InlineData("Inconclusive")]
    public void Non_passing_outcomes_are_unchanged(string outcome)
    {
        var report = Report(outcome, Agt4665Verdicts()) with { FailureClassification = "Kept", Summary = "kept" };

        var settled = ContentVerdictPolicy.RequirePlannedVerdict(report, Plan("requirement-fit"));

        Assert.Equal(report, settled);
    }

    [Theory]
    [InlineData("coding", false)]
    [InlineData("concept", true)]
    public void Completion_gate_and_settlement_share_the_content_aspect(string mode, bool concept)
    {
        var required = ContentVerdictPolicy.RequiredAspect(concept);
        Assert.True(ContentVerdictPolicy.IsContentAspect(required));

        // The settled AGT-4665 report: the gate sees no content verdict for the
        // aspect the settlement would have demanded.
        var refused = CompletionContentPolicy.Decide(new CompletionContentFacts(
            mode, Brief, Brief, Brief, required, null,
            ["build-tests", "lint", "code-quality", "documentation-impact"], []));
        Assert.False(refused.Accepted);
        Assert.Contains($"no content verdict ({required})", refused.Message, StringComparison.Ordinal);

        // A verdict for that same aspect is what the gate accepts.
        var accepted = CompletionContentPolicy.Decide(new CompletionContentFacts(
            mode, Brief, Brief, Brief, required, "pass", [required], []));
        Assert.True(accepted.Accepted, accepted.Message);

        // And it is what the settlement asks for when it is planned.
        Assert.Equal(required, ContentVerdictPolicy.MissingPlannedVerdict(Plan(required), Agt4665Verdicts()));
        Assert.Null(ContentVerdictPolicy.MissingPlannedVerdict(Plan(required),
            [new ReviewVerdictDto(required, "pass", "RemoteAspectVerdict", "ok")]));
    }

    [Theory]
    [InlineData("requirement-fit", true)]
    [InlineData("Concept-Fit", true)]
    [InlineData("tests-and-evidence", false)]
    [InlineData("code-quality", false)]
    [InlineData(null, false)]
    public void Only_requirement_fit_and_concept_fit_are_content_aspects(string? aspect, bool content)
        => Assert.Equal(content, ContentVerdictPolicy.IsContentAspect(aspect));

    private static ReviewVerdictDto[] Agt4665Verdicts() =>
    [
        new("build-tests", "pass", "Verified", "Build and tests passed."),
        new("lint", "pass", "Verified", "Lint passed."),
        new("code-quality", "pass", "RemoteAspectVerdict", "No defects."),
        new("documentation-impact", "pass", "RemoteAspectVerdict", "No documentation impact."),
    ];

    private static ReviewPlanDto Plan(params string[] agentAspects) => new(
        agentAspects.Select(aspect => new ReviewCommandDto(
            $"aspect-{aspect}", aspect, "codex", [],
            ExecutionKind: ReviewCommandKinds.AgentAspect,
            Prompt: $"Review the {aspect} aspect.")).ToArray(),
        agentAspects);

    private static ReviewReportRequest Report(string outcome, IReadOnlyList<ReviewVerdictDto> verdicts)
        => new("executor", "instance", "lease", 1, "report-1", outcome, null, "Remote review finished.",
            new ReviewWorkspaceProofDto("repo", "sha", "sha", "tree", false, false, "identity", "namespace"),
            new ReviewEnvironmentDto("host", "executor", "instance", "Linux", "x64", "10",
                new Dictionary<string, string>(), new Dictionary<string, string>()),
            [], [], verdicts);
}
