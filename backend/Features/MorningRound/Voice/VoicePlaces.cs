using AgentStudio.Prompts;

namespace AgentStudio.MorningRound.Voice;

/// <summary>
/// Where a conversation starts (AGT-5595). <see cref="About"/> tells the model what the text describes.
/// <see cref="Proposes"/> gives it the call that shows an answer as a proposal; no place lets it answer.
/// </summary>
internal sealed record VoicePlace(string Prompt, string About = "", bool Proposes = false)
{
    internal const string ProposalRule =
        "The text numbers the open questions. When you recommend an answer to one of them, or the Owner tells you their answer, call propose_answer with the number "
        + "and the answer. The page then shows a proposal. It decides nothing: say that the Owner answers with a tap on the question.";
}

/// <summary>The places a request can name; the browser sends a word and never instructions.</summary>
internal static class VoicePlaces
{
    internal const string MorningRound = "morning-round";

    private static readonly IReadOnlyDictionary<string, VoicePlace> All = new Dictionary<string, VoicePlace>(StringComparer.Ordinal)
    {
        [MorningRound] = new(RuntimePromptService.MorningRoundVoice),
        ["today"] = Phone("The Owner has the page Today open. It says what needs the Owner, what has changed, how the goals stand and whether the Studio runs.", proposes: true),
        ["question"] = Phone("The Owner has one question open that waits for an answer, and you recommended one of the answers. Explain the choices and your reason.", proposes: true),
        ["team"] = Phone("The Owner has the page Team open. You speak for the whole team: who works on what, what came of it and what comes next."),
        ["member"] = Phone("The Owner has the page about you open. You speak about your own work, your results and your goals."),
    };

    /// <summary>Without a word it is the morning round, as before; an unknown word is null.</summary>
    internal static VoicePlace? Find(string? place) => All.GetValueOrDefault(place ?? MorningRound);

    private static VoicePlace Phone(string about, bool proposes = false) => new(RuntimePromptService.PhoneVoice, about, proposes);
}
