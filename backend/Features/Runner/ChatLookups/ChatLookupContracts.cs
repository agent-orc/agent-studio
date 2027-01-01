using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentStudio.Runner;

/// <summary>
/// One self-contained question to a team member (AGT-5519). The body names no model, tool or
/// level: an unknown field is refused instead of ignored.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record StartChatLookupRequest(
    string? Question,
    ChatLookupRecipient? Recipient,
    ChatLookupPlace? Place = null,
    IReadOnlyList<ChatLookupUtterance?>? Recent = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ChatLookupRecipient(string? InstanceId);

/// <summary>Where the person is, with the page fields of <see cref="ChatNavigationContext"/>.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ChatLookupPlace(string? PageRef = null, string? PageTitle = null, string? PageExcerpt = null);

/// <summary>One earlier utterance of the calling conversation. <see cref="Role"/> is a transcript role.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ChatLookupUtterance(string? Role, string? Text);

/// <summary>The checked answer. A lookup without one failed; there is no unchecked form.</summary>
public sealed record ChatLookupResult(string Spoken, string Text, IReadOnlyList<string> Sources, string Mark);

/// <summary>How well the sources carry the answer.</summary>
public static class ChatLookupMarks
{
    /// <summary>A named source states the answer.</summary>
    public const string Proven = "proven";
    /// <summary>The member concluded the answer from what it read.</summary>
    public const string Derived = "derived";
    /// <summary>The member could not find out.</summary>
    public const string Unknown = "unknown";

    public static bool IsValid(string? mark) => mark is Proven or Derived or Unknown;
}

/// <summary>End states of a stored lookup.</summary>
public static class ChatLookupStates
{
    public const string Done = "done";
    public const string Stopped = "stopped";
    public const string Failed = "failed";
}

/// <summary>Accepted lookup, or a refusal with a stable code and a message for the person.</summary>
internal sealed record ChatLookupStart(int StatusCode, string? Code = null, string? Error = null,
    OrchestratorChatTurnAccepted? Accepted = null);

/// <summary>Reads and bounds a lookup body before anything runs.</summary>
internal static class ChatLookupRequests
{
    internal const int MaxQuestionLength = 2_000;
    internal const int MaxRecent = 8;
    internal const int MaxUtteranceLength = 2_000;
    internal const int MaxPageRefLength = 500;
    internal const int MaxPageTitleLength = 300;
    internal const int MaxPageExcerptLength = 4_000;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The trimmed request, or why it is refused.</summary>
    internal static (StartChatLookupRequest? Request, string? Error) Read(JsonElement body)
    {
        StartChatLookupRequest? request;
        try
        {
            request = body.ValueKind == JsonValueKind.Object ? body.Deserialize<StartChatLookupRequest>(Json) : null;
        }
        catch (JsonException)
        {
            return (null, "A lookup takes question, recipient.instanceId, place (pageRef, pageTitle, pageExcerpt) and recent (role, text) only.");
        }
        if (request is null) return (null, "A lookup needs a JSON object.");
        var question = request.Question?.Trim() ?? "";
        if (question.Length == 0) return (null, "question is required.");
        if (question.Length > MaxQuestionLength) return (null, $"question takes at most {MaxQuestionLength} characters.");
        var member = request.Recipient?.InstanceId?.Trim() ?? "";
        if (member.Length is 0 or > 200) return (null, "recipient.instanceId is required.");
        if (request.Place is { } place && ((place.PageRef?.Length ?? 0) > MaxPageRefLength
                || (place.PageTitle?.Length ?? 0) > MaxPageTitleLength || (place.PageExcerpt?.Length ?? 0) > MaxPageExcerptLength))
            return (null, $"place takes a pageRef up to {MaxPageRefLength}, a pageTitle up to {MaxPageTitleLength} and a pageExcerpt up to {MaxPageExcerptLength} characters.");
        var recent = request.Recent ?? [];
        if (recent.Count > MaxRecent) return (null, $"recent takes at most {MaxRecent} utterances.");
        if (recent.Any(item => item?.Role is not (OrchestratorChatRoles.User or OrchestratorChatRoles.Orchestrator)
                || string.IsNullOrWhiteSpace(item.Text) || item.Text.Length > MaxUtteranceLength))
            return (null, $"Each recent utterance needs the role user or orchestrator and a text up to {MaxUtteranceLength} characters.");
        return (request with { Question = question, Recipient = new(member), Recent = recent }, null);
    }
}
