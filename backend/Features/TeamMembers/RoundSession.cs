using System.Text.Json;
using System.Text.Json.Serialization;
using AgentStudio.MorningRound;

namespace AgentStudio.TeamMembers;

/// <summary>
/// What a round session reads. <see cref="Prompt"/> holds the instructions; <paramref name="Facts"/> and
/// <paramref name="Material"/> are data, and only the facts back a number or a source of the text.
/// </summary>
public sealed record RoundOccurrenceGround(string ProjectId, string Project, DateOnly Date,
    IReadOnlyList<RoundFact> Facts, RoundMaterial Material)
{
    [JsonIgnore]
    internal string Prompt { get; init; } = "";
}

/// <summary>
/// The morning round as a session of a team member sees it (AGT-5544): its grounds, the check of its answer
/// and the place of its text. The round itself lives in <c>backend/Features/MorningRound</c>.
/// </summary>
public interface IRoundSessions
{
    /// <summary>The collected grounds of a session, or null while they are not collected.</summary>
    RoundOccurrenceGround? Ground(TeamMemberOccurrenceReceipt receipt, TeamMemberActivationV1 activation);

    /// <summary>The checked text of an answer, or what is wrong with it and the reason a second refusal is stored with.</summary>
    (RoundTextV1? Text, string? Detail, string? Reason) Read(RoundOccurrenceGround ground, TeamMemberOccurrenceReceipt receipt,
        TeamMemberActivationV1 activation, string answer, JsonSerializerOptions json);

    /// <summary>Stores a checked text; repeating it stores the same text. Returns the reference of the stored text.</summary>
    string Publish(TeamMemberOccurrenceReceipt receipt, RoundOccurrenceGround ground, RoundTextV1 text);
}
