namespace AgentStudio.Runner;

/// <summary>
/// Notes about artifact turns for the conversation's open CLI session (AGT-5437). An artifact turn
/// runs in its own process, so the session did not see it. The notes come from the stored
/// transcript and survive a restart of the API; the session keeps which ones it was told.
/// </summary>
internal static class ChatArtifactNotes
{
    /// <summary>Transcript turns read for one send; older artifact turns are not noted any more.</summary>
    internal const int HistoryTurns = 60;
    private const int MaxUserText = 300;

    /// <summary>
    /// The artifact turns the Studio chat (<paramref name="memberInstanceId"/> null) or one team
    /// member answered, oldest first: each member has its own session.
    /// </summary>
    internal static IReadOnlyList<ChatArtifactNote>? For(IReadOnlyList<OrchestratorChatTurn> history, string? memberInstanceId)
    {
        var notes = history
            .Where(turn => turn.ArtifactTurn && turn.MemberInstanceId == memberInstanceId)
            .Select(reply => new ChatArtifactNote(reply.Id, Render(reply,
                history.FirstOrDefault(turn => turn.Id == reply.ContextReceipt?.UserTurnId)?.Text)))
            .ToArray();
        return notes.Length == 0 ? null : notes;
    }

    private static string Render(OrchestratorChatTurn reply, string? userText)
    {
        var text = string.Join(' ', (userText ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length > MaxUserText) text = text[..MaxUserText].TrimEnd() + "...";
        var stored = (reply.Artifacts ?? []).Where(item => item.Version is not null)
            .Select(item => $"{item.Name} version {item.Version} ({item.Kind})").ToArray();
        return $"- The person wrote: \"{text}\". "
               + (stored.Length == 0 ? "No artifact was stored." : $"Stored: {string.Join(", ", stored)}.");
    }
}
