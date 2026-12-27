using System.Text;
using System.Text.Json;
using AgentStudio.Operator;
using AgentStudio.Shared;
using Xunit;

// clock-independent: the waiting times are fixed labels that are only ordered and serialized.
namespace AgentStudio.Tests;

public sealed class DecisionShortTextTests
{
    private static readonly string Sha = string.Concat(Enumerable.Repeat("a1b2c3d4", 5));

    [Theory]
    [InlineData("## Goal\n\n- **Two servers** share [the load](https://studio.test/a). Use `k3s`! A third sentence.",
        "Two servers share the load. Use k3s!")]
    [InlineData("## Restore plan", "Restore plan")]
    [InlineData("The card waits in 5e-escalated.", "The card waits in escalated.")]
    [InlineData("Version 2.5 is ready, e.g. for the test. It works.", "Version 2.5 is ready, e.g. for the test. It works.")]
    [InlineData("Text before.\n```\nraw log\n```\nText after.", "Text before. Text after.")]
    [InlineData("Keep snake_case_names and 2 * 3 * 4.", "Keep snake_case_names and 2 * 3 * 4.")]
    [InlineData("The deadline is 20261227 for 1234567 files.", "The deadline is 20261227 for 1234567 files.")]
    public void Plain_text_keeps_the_first_two_sentences_without_markup(string markdown, string expected)
        => Assert.Equal(expected, DecisionShortText.Of(markdown, "Title"));

    [Fact]
    public void Commit_hashes_and_run_ids_become_words()
    {
        var text = DecisionShortText.Of(
            $"Commit {Sha} failed ({Sha[..8]}) in run run_{Sha[..32]}. The run {Guid.Empty:D} wrote {Sha[..7]}.", "Title");
        Assert.Equal("the commit failed in the run. the commit wrote the commit.", text);
    }

    [Fact]
    public void Missing_summary_uses_the_title_and_a_long_text_ends_at_a_word()
    {
        Assert.Equal("Restore plan", DecisionShortText.Of(new TaskInfo { Title = "Restore **plan**" }));
        Assert.Equal("Restore plan", DecisionShortText.Of("```\nonly code\n```", "Restore plan"));
        var text = DecisionShortText.Of(new TaskInfo { Summary = string.Join(' ', Enumerable.Repeat("measured", 80)) });
        Assert.InRange(text.Length, 200, DecisionShortText.Limit);
        Assert.EndsWith("measured…", text);
        Assert.InRange(DecisionShortText.Of(new string('x', 600), null).Length, 200, DecisionShortText.Limit);
    }

    [Fact]
    public void Answer_with_120_long_items_stays_below_60_KB_and_keeps_every_item()
    {
        var items = Enumerable.Range(0, 120).Select(index => new DecisionBriefItem(
            $"human-review.ready|PROJ-002|AGT-{5000 + index}|2026-12-27T09:00:00.0000000Z", "card", $"AGT-{5000 + index}",
            DecisionBriefGroups.Accept, new string('ü', 120), string.Join(' ', Enumerable.Repeat("größer", 40)),
            DateTime.UnixEpoch.AddMinutes(index))
        {
            Project = "PROJ-002", ProjectName = "Agent Studio", CardKey = $"AGT-{5000 + index}", Choices = 2,
            HeldCards = 3, Recommended = "Accept",
        }).ToArray();
        var answer = DecisionBriefList.Write(items);
        Assert.True(answer.Length < 60_000, $"The answer has {answer.Length} bytes.");
        using var json = JsonDocument.Parse(answer);
        Assert.Equal(120, json.RootElement.GetProperty("counts").GetProperty("accept").GetInt32());
        var rows = json.RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(items.Select(item => item.OccurrenceId), rows.Select(row => row.GetProperty("occurrenceId").GetString()));
        Assert.All(rows, row => Assert.StartsWith("größer größer größer", row.GetProperty("shortText").GetString()));
        // A few items keep the full text.
        Assert.Contains(items[0].ShortText[..200], Encoding.UTF8.GetString(DecisionBriefList.Write(items[..3])));
    }
}
