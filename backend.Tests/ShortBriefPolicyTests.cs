using AgentStudio.Shared;
using AgentStudio.Tasks;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5865: the decisions about a short brief, without files, clock or worker.</summary>
public sealed class ShortBriefPolicyTests
{
    private static readonly ShortBrief Stored = new("People read it.", ["A page"], [], []) { BriefHash = "now", Language = "English" };

    [Theory]
    [InlineData(TaskStates.Ready, false)]
    [InlineData(TaskStates.HumanReview, false)]
    [InlineData(TaskStates.Completed, true)]
    [InlineData(TaskStates.Archive, true)]
    public void Only_accepted_and_archived_cards_are_finished(string state, bool finished) =>
        Assert.Equal(finished, ShortBriefPolicy.IsFinished(state));

    [Theory]
    [InlineData("now", "English", false, false, false)]
    [InlineData("new", "English", false, false, true)]
    [InlineData("new", "English", true, false, true)]
    [InlineData("new", "English", false, true, false)]
    [InlineData("now", "German", false, false, true)]
    [InlineData("now", "German", true, false, false)]
    [InlineData("now", "German", false, true, false)]
    public void A_stored_short_brief_is_written_again_when_it_no_longer_fits(
        string hash, string language, bool finished, bool gaveUp, bool needed) =>
        Assert.Equal(needed, ShortBriefPolicy.NeedsWriting(Stored, hash, language, finished, gaveUp));

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void A_missing_short_brief_is_written_until_every_try_was_refused(bool gaveUp, bool needed) =>
        Assert.Equal(needed, ShortBriefPolicy.NeedsWriting(null, "now", "English", false, gaveUp));

    [Fact]
    public void A_fitting_short_brief_is_shown_and_nothing_else() =>
        Assert.Equal(new(Stored, false, false, false, false),
            ShortBriefPolicy.Respond(Stored, "now", finished: true, fixture: false, served: true, waiting: true, gaveUp: true));

    [Theory]
    [InlineData(true, false, true, false, false, true)]
    [InlineData(false, false, true, false, false, false)]
    [InlineData(true, true, true, false, false, false)]
    [InlineData(true, false, false, false, false, false)]
    [InlineData(true, false, true, true, false, false)]
    [InlineData(true, false, true, false, true, false)]
    public void Only_a_finished_card_that_a_worker_can_serve_may_ask(
        bool finished, bool fixture, bool served, bool waiting, bool gaveUp, bool canRequest)
    {
        Assert.Equal(new(null, false, waiting, canRequest, gaveUp),
            ShortBriefPolicy.Respond(null, "now", finished, fixture, served, waiting, gaveUp));
        Assert.Equal(new(null, true, waiting, canRequest, gaveUp),
            ShortBriefPolicy.Respond(Stored, "new", finished, fixture, served, waiting, gaveUp));
    }
}
