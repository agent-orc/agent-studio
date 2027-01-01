using System.Text.Json;
using System.Text.RegularExpressions;
using AgentStudio.TeamMembers;

namespace AgentStudio.Runner;

public sealed record ChatNotesReceiptResponse(string WorkspaceId, string InstanceId, IReadOnlyList<string> NoteIds);

internal sealed partial record ChatMemberNotes(string Text, IReadOnlyList<TeamMemberNoteChange?> Changes)
{
    internal static string Instructions(bool isOwner, IReadOnlyList<string> areas) =>
        "Keep project notes only for facts or preferences that will hold beyond this conversation. " +
        (isOwner
            ? "If the owner states a durable preference, record it as kind owner-preference. "
            : "This sender cannot create or change owner-preference notes. ") +
        "For up to three changes, append one fenced studio-notes block at the very end of this answer. " +
        "Use a JSON object with a noteChanges array. Each entry takes action (add, change, expire). " +
        "For change or expire include the exact id and revision from the grounds. " +
        "For add or change include kind (owner-preference, observation, lesson), expires (ISO date or null), " +
        "areas (allowed area IDs) and text (one fact). Only an owner preference may have an empty areas array. " +
        $"Allowed areas: {string.Join(", ", areas)}. " +
        "Studio sets the source to this message. Leave the block out when there is nothing to note.\n";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static string? StripForDisplay(string? text, bool memberTurn) =>
        memberTurn && text is not null && Opening().Match(text) is { Success: true } first
            ? text[..first.Index].TrimEnd()
            : text;

    internal static ChatMemberNotes Parse(string text, bool memberTurn)
    {
        if (!memberTurn) return new(text, []);
        var first = Opening().Match(text);
        if (!first.Success) return new(text, []);
        // The block belongs at the end. Strip an unfinished or malformed trailer
        // from both the transcript and the incremental answer.
        var shown = text[..first.Index].TrimEnd();
        var bodyStart = first.Index + first.Length;
        var end = Closing().Match(text, bodyStart);
        if (!end.Success || !string.IsNullOrWhiteSpace(text[(end.Index + end.Length)..]))
            return new(shown, []);
        try
        {
            var payload = JsonSerializer.Deserialize<Payload>(text[bodyStart..end.Index], Json);
            return new(shown, payload?.NoteChanges ?? []);
        }
        catch (JsonException)
        {
            return new(shown, []);
        }
    }

    private sealed record Payload(IReadOnlyList<TeamMemberNoteChange?>? NoteChanges);

    [GeneratedRegex(@"^[ \t]*```[ \t]*studio-notes[ \t]*(?:\r?\n|\r?$)",
        RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex Opening();

    [GeneratedRegex(@"^[ \t]*```[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex Closing();
}
