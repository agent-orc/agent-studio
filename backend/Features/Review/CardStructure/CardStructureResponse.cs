namespace AgentStudio.Review;

/// <summary>
/// The structure of a card's change (AGT-5862), <c>GET /api/tasks/{jobId}/code-structure</c>.
/// A value that was not measured is null, never zero.
/// </summary>
/// <param name="Delivery">A value of <see cref="CardTestDeliveryStates"/>.</param>
/// <param name="Measurement">The code quality measurement behind links, branches, changes and users.</param>
/// <param name="Coverage">The coverage run behind the tested lines.</param>
/// <param name="Files">The changed product files; each belongs to one of <paramref name="Parts"/>.</param>
/// <param name="OtherFiles">Changed tests, documents and other files that belong to no part.</param>
/// <param name="UnreadFiles">Product files whose change is too large to look for new things.</param>
public sealed record CardStructureResponse(
    string Delivery, string? HeadSha, CardMeasuredAt? Measurement, CardMeasuredAt? Coverage,
    IReadOnlyList<CardPart> Parts, IReadOnlyList<CardPartLink> Links, IReadOnlyList<CardPartFile> Files,
    int OtherFiles, IReadOnlyList<CardNewThing> Created, int UnreadFiles)
{
    internal static CardStructureResponse Empty(string delivery) => new(delivery, null, null, null, [], [], [], 0, [], 0);
}

/// <param name="OlderThanChange">The measured commit does not contain the change of the card.</param>
public sealed record CardMeasuredAt(string Commit, DateTimeOffset At, bool OlderThanChange);

/// <summary>Values of <see cref="CardPart.Area"/>.</summary>
public static class CardPartAreas
{
    public const string Interface = "interface";
    public const string Server = "server";
}

/// <summary>A feature of the product and what the card changed in it. The lines are those of the changed files.</summary>
public sealed record CardPart(
    string Id, string Name, string Area, int Files, int Added, int Removed, int? CoveredLines, int? Lines);

/// <param name="Uses">Uses of files of <paramref name="To"/> by files of <paramref name="From"/>.</param>
public sealed record CardPartLink(string From, string To, int Uses);

/// <param name="IsCode">Lines, branches and users are measured for code, not for templates and styles.</param>
public sealed record CardPartFile(
    string Path, string Part, bool Deleted, bool IsCode, int? CoveredLines, int? Lines, int? Branches, int? Changes, int? UsedBy);

/// <summary>Values of <see cref="CardNewThing.Kind"/>, in the order the view shows them.</summary>
public static class CardNewThingKinds
{
    public const string Address = "address";
    public const string Selector = "selector";
    public const string Setting = "setting";
    public const string Type = "type";
}

/// <param name="Line">The line of the file at the last commit of the card.</param>
public sealed record CardNewThing(string Kind, string Name, string Path, int Line);
