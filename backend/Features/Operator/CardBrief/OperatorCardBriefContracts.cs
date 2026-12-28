namespace AgentStudio.Operator;

/// <summary>
/// Answer of <c>GET /api/operator/cards/{key}/brief</c> (AGT-5587): one card on
/// one phone screen, in plain text. A part that could not be read is empty and
/// named in <see cref="Unavailable"/>.
/// </summary>
/// <param name="State">One of <see cref="CardBriefStates"/>.</param>
/// <param name="Running">Somebody works on the card now.</param>
/// <param name="Summary">The short version of the card; null when it has none.</param>
/// <param name="Steps">The recorded steps of the last round, in their order; a step without a record is missing.</param>
/// <param name="WaitsFor">Cards that have to be done first.</param>
/// <param name="Result">What came out, in one paragraph; null before the delivery or without a report.</param>
/// <param name="Pictures">Addresses of the first result pictures.</param>
/// <param name="PictureCount">All result pictures.</param>
/// <param name="Version">The version the card went live with; null while it is not known to be live.</param>
public sealed record OperatorCardBriefResponse(DateTime At, string TimeZone, string Key, string Title, string Project, string State,
    bool Running, string? Summary, IReadOnlyList<NowStep> Steps, IReadOnlyList<CardBriefWait> WaitsFor, string? Result,
    IReadOnlyList<string> Pictures, int PictureCount, CardBriefVersion? Version, IReadOnlyList<string> Unavailable);

/// <param name="Key">Null when the card does not exist or the reader may not open it.</param>
/// <param name="Title">Null together with <paramref name="Key"/>.</param>
/// <param name="State">One of <see cref="CardBriefStates"/>; null together with <paramref name="Key"/>.</param>
public sealed record CardBriefWait(string? Key, string? Title, string? State);

/// <param name="Name">Version without commit hash; null when only a hash is known.</param>
public sealed record CardBriefVersion(string? Name, DateTime LiveSince);

internal static class CardBriefStates
{
    public const string NotStarted = "not-started";
    public const string InLine = "in-line";
    public const string InWork = "in-work";
    public const string InReview = "in-review";
    public const string WaitsForPerson = "waits-for-person";
    public const string Stuck = "stuck";
    public const string Finished = "finished";
    public const string Live = "live";
    /// <summary>Only for a card in <c>WaitsFor</c>: finished, but a person still has to release it.</summary>
    public const string WaitsForRelease = "waits-for-release";
    /// <summary>Archived without ever being finished.</summary>
    public const string Closed = "closed";
}
