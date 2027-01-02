namespace AgentStudio.Tasks;

/// <summary>
/// AGT-5865: when a card needs a short brief and what the Brief tab may show or ask for. The endpoint
/// and <see cref="CardShortVersionWorker"/> both decide here, from facts they read before.
/// </summary>
internal static class ShortBriefPolicy
{
    /// <summary>A finished card gets its short brief on request only.</summary>
    internal static bool IsFinished(string state) => state is TaskStates.Completed or TaskStates.Archive;

    /// <summary>
    /// True when the stored short brief does not fit the present brief. A new reader language counts for
    /// open cards only. A brief whose answers were all refused is left alone.
    /// </summary>
    internal static bool NeedsWriting(ShortBrief? stored, string briefHash, string language, bool finished, bool gaveUp) =>
        !gaveUp && (stored?.BriefHash != briefHash || (!finished && stored.Language != language));

    /// <summary>What the Brief tab reads. <paramref name="served"/>: a worker runs on this host.</summary>
    internal static ShortBriefResponse Respond(
        ShortBrief? stored, string briefHash, bool finished, bool fixture, bool served, bool waiting, bool gaveUp) =>
        stored?.BriefHash == briefHash
            ? new(stored, false, false, false, false)
            : new(null, Changed: stored is not null, waiting,
                CanRequest: finished && served && !fixture && !waiting && !gaveUp, gaveUp);
}
