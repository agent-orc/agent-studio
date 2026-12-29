using System.Text.Json;
using AgentStudio.MorningRound;
using AgentStudio.Speech;
using AgentStudio.TestSupport;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the dates are only text that is read aloud.

/// <summary>AGT-5606: what is read aloud, the voice of a role, and the state of a round's sound.</summary>
public sealed class RoundSpeechTextTests
{
    private static readonly RoundFact[] Facts =
    [
        new("bugs.open", RoundSourceKinds.Figure, "bugs", "12", RoundFactForms.Number),
        new("day", RoundSourceKinds.Deploy, "deploy-83", "2026-11-02", RoundFactForms.Date),
        new("share", RoundSourceKinds.Figure, "share", "87.5%"),
    ];

    [Theory]
    [InlineData("{f:bugs.open} bugs are open.", "12 bugs are open.")]
    [InlineData("It is live since {f:day}.", "It is live since 2 November 2026.")]
    [InlineData("{f:share} of the tests pass.", "87.5 percent of the tests pass.")]
    [InlineData("AGT-12 waits, WM2-7 too.", "A G T 12 waits, W M 2 7 too.")]
    [InlineData("It costs $12.40 & lasts ~3 days.", "It costs 12.40 dollars and lasts about 3 days.")]
    [InlineData("€3 million, 20 %.", "3 million euros, 20 percent.")]
    [InlineData("From v3.1 → v3.2, see #4.", "From version 3.1 to version 3.2, see number 4.")]
    [InlineData("`load_all` is *slow*.", "load all is slow.")]
    [InlineData("{f:gone} bugs are open.", "unknown bugs are open.")]
    [InlineData("A well-known follow-up at 07:12.", "A well-known follow-up at 07:12.")]
    public void Values_and_signs_are_written_out(string written, string spoken)
        => Assert.Equal(spoken, RoundSpokenText.Speakable(written, Facts));

    [Fact]
    public void The_main_sentence_and_the_details_make_up_to_four_parts()
    {
        var text = new RoundTextV1 { Say = "Main.", Details = ["One.", "Two.", "Three."] };
        Assert.Equal(["Main."], RoundSpokenText.Parts(text with { Details = [] }));
        Assert.Equal(["Main.", "One.", "Two.", "Three."], RoundSpokenText.Parts(text));
        Assert.Equal(["Main.", "One.", "Two.", "Three. Four."], RoundSpokenText.Parts(text with { Details = ["One.", "Two.", "Three", "Four."] }));
    }

    [Fact]
    public void The_texts_written_for_the_voice_are_read_instead_of_the_main_sentence_and_the_details()
    {
        var text = new RoundTextV1 { Say = "Main.", Details = ["One."], Facts = Facts, Spoken = ["Good morning.", "{f:bugs.open} bugs are open."] };
        Assert.Equal(["Good morning.", "12 bugs are open."], RoundSpokenText.Parts(text));
    }

    [Theory]
    [InlineData("chief-of-staff", "Gacrux")]
    [InlineData("release-manager", "Fenrir")]
    [InlineData("deployment-hosting", "Algenib")]
    [InlineData("quality-lead", "Kore")]
    [InlineData("review-lead", "Sulafat")]
    [InlineData("cost-controller", "Schedar")]
    public void Every_role_of_the_round_has_its_voice(string role, string voice)
        => Assert.Equal(new RoundVoice(voice, "calm, friendly, clear", 1, null), RoundVoice.Of(role));

    [Fact]
    public void The_voices_are_the_ones_the_page_offers()
    {
        using var recorded = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepositoryRoot.Find(), "testdata", "speech-voices.json")));
        Assert.Equal(recorded.RootElement.GetProperty("voices").EnumerateArray().Select(voice => voice.GetString()!), SpeechVoices.All.Order(StringComparer.Ordinal));
        Assert.All(recorded.RootElement.GetProperty("roles").EnumerateObject(), role => Assert.Equal(role.Value.GetString(), RoundVoice.Of(role.Name).Voice));
    }

    [Fact]
    public void The_team_file_sets_voice_speed_and_length_and_an_unknown_voice_leaves_the_one_of_the_role()
    {
        Assert.Equal(RoundVoice.Of("quality-lead"), RoundVoice.Of("quality-lead", null, null, null));
        Assert.Equal(new RoundVoice("Puck", Rate: 1.15, FixedParts: 2), RoundVoice.Of("quality-lead", "Puck", 1.15m, 2));
        Assert.Equal(new RoundVoice("Kore", Rate: 0.9), RoundVoice.Of("quality-lead", "Alto", 0.9m, null));
    }

    [Theory]
    [InlineData(false, true, true, 4, 4, 0, "off")]
    [InlineData(true, true, true, 4, 4, 0, "limit")]
    [InlineData(true, false, false, 4, 4, 0, "ready")]
    [InlineData(true, false, false, 4, 3, 0, "no-key")]
    [InlineData(true, false, false, 0, 0, 0, "no-key")]
    [InlineData(true, false, true, 4, 1, 2, "preparing")]
    [InlineData(true, false, true, 4, 2, 2, "ready")]
    [InlineData(true, false, true, 4, 0, 4, "none")]
    [InlineData(true, false, true, 0, 0, 0, "none")]
    public void The_state_names_the_first_reason(bool enabled, bool limit, bool key, int parts, int spoken, int failed, string state)
        => Assert.Equal(state, RoundSpeechState.Of(enabled, limit, key, parts, spoken, failed));
}
