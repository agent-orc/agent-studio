using AgentStudio.TeamMembers;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5579: the comparison of two answers with the facts they were written from.</summary>
public sealed class SampleFactsTests
{
    private const string Red = "The deploy of 14:20 is red. 3 of 212 tests fail.";
    private const string RedAnswer = "The 14:20 deploy is red: 3 of 212 tests fail.";

    [Fact]
    public void The_fixed_facts_have_values_to_compare()
    {
        Assert.Equal([["14:20", "3", "212", "red"], ["09:30", "212", "green", "nothing to do"], ["17:00", "2.9", "4", "blocked"]],
            PresentationSamples.Questions.Select(sample => SampleFacts.Read(sample.Facts).ToArray()));
    }

    [Theory]
    [InlineData("Red, I'm afraid. Three tests out of 212 failed in the deploy from 2:20 pm.")]
    [InlineData("Sorry! The deploy isn't green but red. Of 212 tests, 3 fail (14:20).")]
    public void The_same_facts_in_other_words_are_the_same(string draft)
    {
        var comparison = SampleFacts.Compare(Red, RedAnswer, draft);
        Assert.True(comparison.SameFacts, string.Join(", ", comparison.MissingInDraft));
    }

    [Theory]
    [InlineData("The deploy from 14:20 is red, some of 212 tests fail.", "3")]
    [InlineData("The deploy is red. 3 of 212 tests fail.", "14:20")]
    [InlineData("The deploy of 14:20 is green. 3 of 212 tests fail.", "red")]
    [InlineData("The deploy of 14:20 is not red. 3 of 212 tests fail.", "red")]
    [InlineData("The deploy of 14:20 isn’t really red. 3 of 212 tests fail.", "red")]
    [InlineData("The deploy of 14:20 is red. 3.5 of 2120 tests fail.", "3", "212")]
    [InlineData("All good.", "14:20", "3", "212", "red")]
    public void A_missing_value_or_a_changed_state_is_named_for_its_answer(string answer, params string[] missing)
    {
        var draft = SampleFacts.Compare(Red, RedAnswer, answer);
        Assert.Equal((false, 0), (draft.SameFacts, draft.MissingInCurrent.Count));
        Assert.Equal(missing, draft.MissingInDraft);
        Assert.Equal(missing, SampleFacts.Compare(Red, answer, RedAnswer).MissingInCurrent);
    }

    [Theory]
    [InlineData("Everything is green since 9:30 am, 212 of 212. There is nothing you need to do.")]
    [InlineData("09:30, green, 212 tests. No action needed.")]
    [InlineData("Green at 9:30 with 212 tests passed. You don't have to do anything.")]
    public void Nothing_to_do_has_more_than_one_form(string answer) =>
        Assert.True(SampleFacts.Compare(PresentationSamples.Questions[1].Facts, answer, answer).SameFacts);

    [Fact]
    public void A_version_ends_with_the_sentence_and_no_blocked_cards_is_a_changed_state()
    {
        var facts = PresentationSamples.Questions[2].Facts;
        var comparison = SampleFacts.Compare(facts, "Decide by 5 p.m. about release 2.9. It blocks four cards.",
            "By 17:00 I need a decision on 2.9. No cards are blocked, 4 wait.");
        Assert.Empty(comparison.MissingInCurrent);
        Assert.Equal(["blocked"], comparison.MissingInDraft);
    }
}
