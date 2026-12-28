using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the fixed timestamps are pure policy inputs, never compared with wall time.

/// <summary>
/// The rule for the comment of a recorded answer (AGT-5555): it can be kept or
/// extended, and never changed.
/// </summary>
public sealed class WorkbenchDecisionCommentPolicyTests
{
    private const string Before = "2026-11-02T09:00:00Z";
    private const string Now = "2026-11-02T12:00:00Z";
    private static readonly WorkbenchDecisionComment First = new("Shortest way.", "Robert", Before);

    [Fact]
    public void A_first_comment_is_trimmed_and_signed_by_the_server()
    {
        var sent = Answer("route", " Shortest way. ") with { CommentEntries = [new("Invented", "Mallory", Before)] };

        var written = Assert.Single(Keep([], [sent]).Responses);

        Assert.Equal<WorkbenchDecisionComment>([new("Shortest way.", "Ada", Now)], written.CommentEntries!);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void An_answer_without_a_comment_has_no_entries(string? comment)
    {
        var sent = Answer("route", comment) with { CommentEntries = [new("Invented", "Mallory", Before)] };

        Assert.Null(Assert.Single(Keep([], [sent]).Responses).CommentEntries);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Shortest way.\n")]
    public void A_comment_that_is_left_out_or_repeated_stays(string? comment)
    {
        var written = Assert.Single(Keep([Recorded("route")], [Answer("route", comment)]).Responses);

        Assert.Equal("Shortest way.", written.Comment);
        Assert.Equal<WorkbenchDecisionComment>([First], written.CommentEntries!);
    }

    [Fact]
    public void Text_after_the_earlier_comment_becomes_one_signed_paragraph()
    {
        var written = Assert.Single(Keep([Recorded("route")], [Answer("route", "Shortest way.\nStill true.\n\nAnd cheap.")]).Responses);

        Assert.Equal("Shortest way.\n\nStill true.\n\nAnd cheap.", written.Comment);
        Assert.Equal<WorkbenchDecisionComment>([First, new("Still true.\n\nAnd cheap.", "Ada", Now)], written.CommentEntries!);
    }

    [Theory]
    [InlineData("Longest way.")]
    [InlineData("Shortest")]
    [InlineData("Shortest way.No.")]
    [InlineData("No. Shortest way.")]
    public void Changed_earlier_text_is_refused_and_writes_nothing(string comment)
    {
        var (responses, error) = Keep([Recorded("route"), Recorded("proof")], [Answer("proof", null), Answer("route", comment)]);

        Assert.Empty(responses);
        Assert.Contains("'route' cannot be changed", error);
    }

    [Fact]
    public void A_note_without_an_answer_can_still_be_replaced()
    {
        var note = Recorded("route") with { SelectedOptionIds = [] };

        var written = Assert.Single(Keep([note], [Answer("route", "Something else.")]).Responses);

        Assert.Equal<WorkbenchDecisionComment>([new("Something else.", "Ada", Now)], written.CommentEntries!);
    }

    [Theory]
    [InlineData(true, new[] { "proof", "route" })]
    [InlineData(false, new[] { "proof" })]
    public void Only_a_commented_answer_is_kept_when_the_request_does_not_name_it(bool keepOmitted, string[] expected)
    {
        var recorded = new[] { Recorded("route"), Answer("silent", null), Recorded("note") with { SelectedOptionIds = [] } };

        var written = WorkbenchDecisionContracts.KeepComments(recorded, [Answer("proof", null)], "Ada", Now, keepOmitted).Responses;

        Assert.Equal(expected, written.Select(response => response.DecisionId));
    }

    [Theory]
    [InlineData(true, false, "Ask the vendor.")]
    [InlineData(false, true, "Ask the vendor.")]
    [InlineData(false, true, null)]
    [InlineData(true, true, "Ask the vendor.")]
    [InlineData(true, true, "Shortest way. Then ask.")]
    public void An_own_answer_is_replaced_and_leaves_no_comment_behind(bool sendsOwn, bool recordedOwn, string? text)
    {
        var recorded = recordedOwn ? Own(First.Text) with { CommentEntries = [First] } : Recorded("route");

        var written = Assert.Single(Keep([recorded], [sendsOwn ? Own(text) : Answer("route", text)]).Responses);

        Assert.Equal((sendsOwn, text), (written.OwnAnswer, written.Comment));
        IEnumerable<WorkbenchDecisionComment> entries = text is null ? [] : [new(text, "Ada", Now)];
        Assert.Equal(entries, written.CommentEntries ?? []);
    }

    [Fact]
    public void An_own_answer_stays_when_the_request_does_not_name_it_or_only_adds_a_paragraph()
    {
        var recorded = Own(First.Text) with { CommentEntries = [First] };

        Assert.Contains(recorded, Keep([recorded], [Answer("proof", null)]).Responses);

        var added = Assert.Single(Keep([recorded], [Own("Shortest way.\n\nAnd cheap.") with { OwnAnswer = false }]).Responses);
        Assert.True(added.OwnAnswer);
        Assert.Equal<WorkbenchDecisionComment>([First, new("And cheap.", "Ada", Now)], added.CommentEntries!);
    }

    private static WorkbenchDecisionResponse Own(string? text) =>
        Answer("route", text) with { SelectedOptionIds = [], OwnAnswer = true };

    private static (List<WorkbenchDecisionResponse> Responses, string? Error) Keep(
        WorkbenchDecisionResponse[] recorded, WorkbenchDecisionResponse[] sent) =>
        WorkbenchDecisionContracts.KeepComments(recorded, sent, "Ada", Now, keepOmitted: true);

    private static WorkbenchDecisionResponse Recorded(string question) =>
        Answer(question, First.Text) with { CommentEntries = [First] };

    private static WorkbenchDecisionResponse Answer(string question, string? comment) =>
        new() { DecisionId = question, Kind = "single", SelectedOptionIds = ["direct"], Comment = comment };
}
