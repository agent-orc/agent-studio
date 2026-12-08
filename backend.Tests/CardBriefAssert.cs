using AgentStudio.Tasks;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// Checks the card-writing guide format (AGT-4726) on a created card: a
/// summary for people and the brief sections Goal, Why, Do, Not in this card
/// and Acceptance, in that order, as level-2 headings outside code fences.
/// </summary>
internal static class CardBriefAssert
{
    public static void HasSummaryAndSections(TaskInfo card) =>
        HasSummaryAndSections(card.Summary, File.ReadAllText(Path.Combine(card.FolderPath, "prompt.md")));

    public static void HasSummaryAndSections(string? summary, string prompt)
    {
        Assert.False(string.IsNullOrWhiteSpace(summary), "The card has no summary.");
        Assert.True(summary!.Length <= AgentStudio.TaskServer.Contracts.TaskSummaryText.MaxLength);
        var headings = new List<string>();
        var fenced = false;
        foreach (var line in prompt.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal)) fenced = !fenced;
            else if (!fenced && line.StartsWith("## ", StringComparison.Ordinal)) headings.Add(line[3..].Trim());
        }
        Assert.Equal(CardBrief.SectionHeadings, headings.Where(CardBrief.SectionHeadings.Contains));
        Assert.Equal(CardBrief.SectionHeadings.Count, headings.Distinct().Count(CardBrief.SectionHeadings.Contains));
    }
}
