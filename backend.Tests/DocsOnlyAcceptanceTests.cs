using System.Text.Json;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5228: the docs-only acceptance evidence class.</summary>
public sealed class DocsOnlyAcceptanceTests
{
    [Theory]
    [InlineData("README.md")]
    [InlineData("docs/concepts/acceptance.md")]
    [InlineData("backend/Features/Tasks/NOTES.md")]
    [InlineData("docs/notes/plain.txt")]
    [InlineData("docs/images/flow.png")]
    [InlineData("docs/images/flow.JPG")]
    public void Documentation_paths_are_documentation_only(string path)
        => Assert.True(DocsOnlyAcceptanceClassifier.IsDocumentationOnly([path]));

    [Theory]
    [InlineData(".agents/skills/operator/SKILL.md")]
    [InlineData(".agent-studio/project.md")]
    [InlineData(".agent-studio/project.yml")]
    [InlineData(".github/workflows/ci.yml")]
    [InlineData(".github/copilot-instructions.md")]
    [InlineData("package-lock.json")]
    [InlineData("frontend/package.json")]
    [InlineData("backend/Agent.csproj")]
    [InlineData("backend/Feature.cs")]
    [InlineData("scripts/release.sh")]
    [InlineData("docs/tools/check.sh")]
    [InlineData("docs/tools/check.ps1")]
    [InlineData("docs/tools/check.py")]
    [InlineData("docs/site/app.js")]
    [InlineData("docs/site/app.mjs")]
    [InlineData("docs/site/app.ts")]
    [InlineData("notes.txt")]
    [InlineData("assets/logo.png")]
    [InlineData("results/report.json")]
    [InlineData("docs/data/table.json")]
    [InlineData("prompts/coding.md")]
    public void Code_configuration_and_files_outside_docs_are_not_documentation_only(string path)
        => Assert.False(DocsOnlyAcceptanceClassifier.IsDocumentationOnly([path]));

    [Fact]
    public void One_script_among_markdown_files_is_not_documentation_only()
    {
        string[] paths = ["README.md", "docs/concepts/a.md", "scripts/deploy.sh", "docs/concepts/b.md"];
        Assert.False(DocsOnlyAcceptanceClassifier.IsDocumentationOnly(paths));
        Assert.Equal("scripts/deploy.sh", DocsOnlyAcceptanceClassifier.FirstNonDocumentationPath(paths));
    }

    [Fact]
    public void A_workflow_or_package_lock_among_markdown_files_is_not_documentation_only()
    {
        Assert.False(DocsOnlyAcceptanceClassifier.IsDocumentationOnly(["docs/a.md", ".github/workflows/build.yml"]));
        Assert.False(DocsOnlyAcceptanceClassifier.IsDocumentationOnly(["docs/a.md", "frontend/package-lock.json"]));
    }

    [Fact]
    public void An_unknown_or_empty_change_set_is_not_documentation_only()
    {
        Assert.False(DocsOnlyAcceptanceClassifier.IsDocumentationOnly(null));
        Assert.False(DocsOnlyAcceptanceClassifier.IsDocumentationOnly([]));
    }

    [Theory]
    [InlineData("<html><body><h1>Concept</h1></body></html>", true)]
    [InlineData("<html><body><script src=\"app.js\"></script></body></html>", false)]
    [InlineData("<html><body><a href=\"javascript:alert(1)\">x</a></body></html>", false)]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\" onload=\"run()\"></svg>", false)]
    [InlineData(null, false)]
    public void A_documentation_page_counts_only_when_its_content_is_known_and_has_no_script(string? content, bool expected)
    {
        Assert.Equal(expected, DocsOnlyAcceptanceClassifier.IsDocumentationOnly(
            ["docs/concepts/page.html", "docs/concepts/page.md"], _ => content));
        Assert.False(DocsOnlyAcceptanceClassifier.IsDocumentationOnly(["docs/concepts/page.html"]));
        Assert.False(DocsOnlyAcceptanceClassifier.IsDocumentationOnly(["site/page.html"], _ => content));
    }

    [Fact]
    public void Satisfied_facts_give_the_docs_only_class()
    {
        var verdict = DocsOnlyAcceptancePolicy.Decide(new(false, true, true, true, true));
        Assert.True(verdict.Satisfied);
        Assert.Equal("docs-only", new DocsOnlyAcceptanceEvidence(true, verdict.Reason, "review_1", null).EvidenceClass);
    }

    [Theory]
    [InlineData(true, true, true, true, true, "Decision cards")]
    [InlineData(false, false, true, true, true, "applicable build/test gate")]
    [InlineData(false, true, false, true, true, "more than documentation")]
    [InlineData(false, true, true, false, true, "passed review")]
    [InlineData(false, true, true, true, false, "not verified")]
    public void Each_missing_fact_refuses_the_docs_only_class(bool decision, bool noGate, bool docs, bool passed,
        bool verified, string reason)
    {
        var verdict = DocsOnlyAcceptancePolicy.Decide(new(decision, noGate, docs, passed, verified));
        Assert.False(verdict.Satisfied);
        Assert.Contains(reason, verdict.Reason);
        Assert.Null(new DocsOnlyAcceptanceEvidence(false, verdict.Reason, "review_1", null).EvidenceClass);
    }

    [Fact]
    public void Team_reviewers_see_the_docs_only_class_in_their_grounds()
    {
        var card = new TaskInfo { Id = "concept-card", Key = "AGT-1", Title = "Concept", State = TaskStates.HumanReview,
            FolderPath = Path.Combine(Path.GetTempPath(), "agt-5228-missing-card") };
        var readiness = new AcceptanceReadinessItem("concept-card", "wp::AGT-1", "AGT-1", "Demo", "Concept",
            AcceptanceReadinessClasses.Ready, "Ready", "Ready", "admitted", "", null, null, null, null, null, null, false);

        using var satisfied = JsonDocument.Parse(AcceptanceTeamDecisions.Evidence(card, readiness, "held",
            new DocsOnlyAcceptanceEvidence(true, "Documentation-only delivery.", "review_1", new string('a', 40))));
        var evidence = satisfied.RootElement.GetProperty("acceptanceEvidence");
        Assert.Equal("docs-only", evidence.GetProperty("evidenceClass").GetString());
        Assert.Equal("review_1", evidence.GetProperty("reviewId").GetString());

        using var code = JsonDocument.Parse(AcceptanceTeamDecisions.Evidence(card, readiness, "held",
            new DocsOnlyAcceptanceEvidence(false, "The delivery changes more than documentation.", "review_1", null)));
        Assert.Equal(JsonValueKind.Null, code.RootElement.GetProperty("acceptanceEvidence")
            .GetProperty("evidenceClass").ValueKind);
    }
}
