using AgentStudio.Runner;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// The shared builder of system card text (AGT-4726) and the review concern
/// follow-up that the local orchestrator and the remote review plane both build.
/// </summary>
public sealed class CardBriefTests
{
    [Fact]
    public void Prompt_renders_the_guide_sections_in_order_with_lf_line_endings()
    {
        var brief = new CardBrief("People summary.", "Goal text.", "Why\r\ntext.", "Do text.", "Not text.", "- Check.");

        Assert.Equal("## Goal\n\nGoal text.\n\n## Why\n\nWhy\ntext.\n\n## Do\n\nDo text.\n\n"
            + "## Not in this card\n\nNot text.\n\n## Acceptance\n\n- Check.\n", brief.Prompt);
        Assert.Equal("People summary.", brief.CardSummary);
        var request = brief.Apply(new AgentStudio.Shared.CreateTaskRequest { Title = "Kept", CreationSource = "deployment" });
        Assert.Equal(("Kept", "deployment", brief.CardSummary, brief.Prompt),
            (request.Title, request.CreationSource, request.Summary, request.PromptMarkdown));
    }

    [Fact]
    public void Long_summary_and_blank_sections_never_fail_the_create()
    {
        var brief = new CardBrief(new string('s', TaskSummaryText.MaxLength + 50), "Goal.", " ", "", "Not.", "Done.");

        Assert.Equal(TaskSummaryText.MaxLength, brief.CardSummary.Length);
        Assert.EndsWith("…", brief.CardSummary, StringComparison.Ordinal);
        Assert.Contains("## Why\n\n" + CardBrief.EmptySection, brief.Prompt);
        Assert.Contains("## Do\n\n" + CardBrief.EmptySection, brief.Prompt);
        Assert.Equal("Goal.", (brief with { Summary = " " }).CardSummary);
        CardBriefAssert.HasSummaryAndSections(brief.CardSummary, brief.Prompt);
    }

    [Fact]
    public void Review_concern_follow_up_keeps_the_findings_in_the_guide_form()
    {
        var findings = new[] { new ReviewFollowUpFinding("code-quality", "concerns", "The cache key ignores the tenant.") };

        var brief = ReviewFollowUpCards.Concerns("AGT-1", "review-7", findings);

        CardBriefAssert.HasSummaryAndSections(brief.CardSummary, brief.Prompt);
        Assert.Contains("The cache key ignores the tenant.", brief.Prompt);
        Assert.Contains("Source card: AGT-1. The source was already accepted or integrated", brief.Prompt);
        Assert.Contains("[[TASK_DONE]]", brief.Prompt);
        Assert.Contains("review-7", brief.CardSummary);
    }
}
