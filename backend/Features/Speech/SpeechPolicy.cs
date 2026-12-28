namespace AgentStudio.Speech;

internal static class SpeechModels
{
    internal const string Flash = "gemini-3.8-flash-tts";
    /// <summary>Speaks when <see cref="Flash"/> refuses for quota.</summary>
    internal const string FlashLite = "gemini-3.8-flash-lite-tts";
    internal static readonly IReadOnlyList<string> All = [Flash, FlashLite];
}

/// <summary>The voices of the model, as listed at https://aistudio.google.com/docs/speech-generation on 28 December 2026.</summary>
internal static class SpeechVoices
{
    internal const string DefaultStyle = "calm, friendly, clear";

    internal static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        "Zephyr", "Puck", "Charon", "Kore", "Fenrir", "Leda", "Orus", "Aoede", "Callirrhoe", "Autonoe", "Enceladus",
        "Iapetus", "Umbriel", "Algieba", "Despina", "Erinome", "Algenib", "Rasalgethi", "Laomedeia", "Achernar",
        "Alnilam", "Schedar", "Gacrux", "Pulcherrima", "Achird", "Zubenelgenubi", "Vindemiatrix", "Sadachbia",
        "Sadaltager", "Sulafat",
    };
}

/// <summary>
/// The list price of a sound, from https://aistudio.google.com/docs/pricing on 28 December 2026. It is a calculation:
/// the answer names no price, the text counts as one token per four characters, and a free key costs nothing.
/// </summary>
internal static class SpeechPrices
{
    private const decimal AudioTokensPerSecond = 25;
    private const decimal CharactersPerToken = 4;
    private const decimal Million = 1_000_000;
    /// <summary>Google announced the second price for this day.</summary>
    private static readonly DateOnly Raise = new(2027, 1, 1);

    internal static decimal Usd(string model, SpeechRequest request, double seconds, DateOnly day)
    {
        var (text, audio) = (model, day >= Raise) switch
        {
            (SpeechModels.FlashLite, false) => (0.50m, 6m),
            (SpeechModels.FlashLite, true) => (1.00m, 12m),
            (_, false) => (0.50m, 9m),
            (_, true) => (1.00m, 18m),
        };
        return (request.Text.Length + request.Style.Length) / CharactersPerToken * text / Million
            + (decimal)seconds * AudioTokensPerSecond * audio / Million;
    }
}

/// <summary>Why a request to Google brought no sound.</summary>
internal enum SpeechFailure
{
    /// <summary>The limit per minute or day is used up.</summary>
    Quota,
    /// <summary>Google was not reachable or had an error of its own.</summary>
    Unavailable,
    /// <summary>Google does not accept the key.</summary>
    KeyRefused,
    /// <summary>Google does not accept the request.</summary>
    Rejected,
    /// <summary>The answer holds no sound that can be read.</summary>
    NoSound,
}

/// <summary>The next request for a sound: its number, its model and the pause before it.</summary>
internal sealed record SpeechAttempt(int Number, string Model, TimeSpan Pause)
{
    internal const int Most = 3;
    internal static readonly SpeechAttempt First = new(1, SpeechModels.Flash, TimeSpan.Zero);
    private static readonly TimeSpan MinuteLimit = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan LongestPause = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ShortPause = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The request after a failed one, or null to give up. A quota answer changes to the second model at once
    /// and then waits for the minute limit. A person who waits for the sound (<paramref name="mayWait"/> false)
    /// gets the second model, but no pause.
    /// </summary>
    internal SpeechAttempt? After(SpeechFailure failure, TimeSpan? retryAfter, bool mayWait)
    {
        if (Number >= Most) return null;
        return failure switch
        {
            SpeechFailure.Quota when Model != SpeechModels.FlashLite => new(Number + 1, SpeechModels.FlashLite, TimeSpan.Zero),
            SpeechFailure.Quota when mayWait => new(Number + 1, Model, retryAfter is not { } asked || asked <= TimeSpan.Zero
                ? MinuteLimit : asked < LongestPause ? asked : LongestPause),
            SpeechFailure.Unavailable or SpeechFailure.NoSound when mayWait => new(Number + 1, Model, ShortPause),
            _ => null,
        };
    }
}
