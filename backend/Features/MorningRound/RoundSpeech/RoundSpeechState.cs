namespace AgentStudio.MorningRound;

/// <summary>The state of a round's sound.</summary>
internal static class RoundSpeechState
{
    internal const string Ready = "ready";
    internal const string Off = "off";
    internal const string NoKey = "no-key";
    internal const string Limit = "limit";
    internal const string Preparing = "preparing";
    internal const string None = "none";

    /// <summary>
    /// The first that holds. A round whose parts are all stored is ready without a key, since nothing is left to ask
    /// Google for. A part that failed is not waited for.
    /// </summary>
    internal static string Of(bool enabled, bool limitReached, bool hasKey, int parts, int spoken, int failed) => true switch
    {
        _ when !enabled => Off,
        _ when limitReached => Limit,
        _ when parts > 0 && spoken == parts => Ready,
        _ when !hasKey => NoKey,
        _ when spoken + failed < parts => Preparing,
        _ => spoken > 0 ? Ready : None,
    };
}
