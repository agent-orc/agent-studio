using AgentStudio.Speech;

namespace AgentStudio.MorningRound;

/// <summary>
/// How a member speaks. <paramref name="Rate"/> is the speed of the player, and <paramref name="FixedParts"/> the
/// number of parts it always plays; null leaves that to the person.
/// </summary>
internal sealed record RoundVoice(string Voice, string Style = SpeechVoices.DefaultStyle, double Rate = 1, int? FixedParts = null)
{
    /// <summary>The default voice of a role.</summary>
    internal static RoundVoice Of(string roleId) => new(roleId switch
    {
        "chief-of-staff" => "Gacrux",
        "release-manager" => "Fenrir",
        "deployment-hosting" => "Algenib",
        "quality-lead" => "Kore",
        "review-lead" => "Sulafat",
        "cost-controller" => "Schedar",
        _ => "Charon",
    });

    /// <summary>
    /// The default of a role with what the team file sets for the member. The file may name a voice this version
    /// does not have; the member then speaks with the voice of the role.
    /// </summary>
    internal static RoundVoice Of(string roleId, string? voice, decimal? rate, int? parts)
    {
        var role = Of(roleId);
        return role with
        {
            Voice = voice is not null && SpeechVoices.All.Contains(voice) ? voice : role.Voice,
            Rate = (double)(rate ?? 1), FixedParts = parts,
        };
    }
}
