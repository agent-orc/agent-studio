using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace AgentStudio.MorningRound.Voice;

/// <param name="KeyStored">The workspace holds a usable Google key.</param>
/// <param name="CanEdit">The reader is the Owner, who alone changes the setting and talks.</param>
public sealed record VoiceConversationResponse(bool Enabled, bool KeyStored, bool CanEdit);

public sealed record SetVoiceConversationRequest(bool? Enabled);

/// <summary>
/// The member to talk to and the text its page shows. <paramref name="Place"/> is a word of <see cref="VoicePlaces"/> and
/// <paramref name="PageTitle"/> the title of that page; the morning round sends neither.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record StartVoiceSessionRequest(string? InstanceId, string? PageText, string? Place = null, string? PageTitle = null);

/// <summary>
/// What the browser needs for one conversation. <paramref name="Token"/> starts one session and works only with
/// <paramref name="Setup"/>. <paramref name="LookupModel"/> is the member's strong model, or null when it has none.
/// </summary>
public sealed record VoiceSessionResponse(string Token, DateTimeOffset ExpiresAt, JsonObject Setup, string? LookupModel);
