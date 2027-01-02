namespace AgentStudio.Tasks;

/// <summary>
/// AGT-5868: the cards connected with one card. Every connection is recorded. A card the person may
/// not read is in no list; <c>Hidden</c> counts those cards.
/// </summary>
public sealed record CardConnectionsResponse(
    string IntegrationBranch,
    /// <summary>The <c>dependsOn</c> targets of the card, in the order of the card.</summary>
    IReadOnlyList<CardConnection> NeededFirst,
    /// <summary>The cards whose <c>dependsOn</c> names this card.</summary>
    IReadOnlyList<CardConnection> BuildsOn,
    /// <summary>The cards that repair a stopped delivery of this card, oldest first.</summary>
    IReadOnlyList<CardConnection> Repairs,
    /// <summary>Every other recorded relation in both directions. A card of a list above is not repeated.</summary>
    IReadOnlyList<CardConnection> Others,
    CardSameFiles SameFiles,
    /// <summary>The cards created from this planning or concept card.</summary>
    IReadOnlyList<CardConnection> SubCards,
    int Hidden,
    /// <summary>The recorded work branch of the card; null when no record holds one.</summary>
    string? Branch,
    DateTime CreatedAt,
    /// <summary>The Dossier link of the card; null when the card belongs to no concept.</summary>
    TaskDossier? Dossier);

/// <param name="Title">Null when no card with this key exists.</param>
/// <param name="Lane">Null when no card with this key exists.</param>
/// <param name="Relation">For <c>Others</c>: one of <see cref="CardRelations"/>.</param>
/// <param name="BroughtDelivery">For <c>Repairs</c>: whether this card brought the delivery to the integration branch.</param>
/// <param name="Files">For <c>SameFiles</c>: how many files both cards changed; null when no record holds the files.</param>
public sealed record CardConnection(string Key, string? Title, string? Lane, string? Relation = null,
    bool? BroughtDelivery = null, int? Files = null);

/// <param name="Rule">One of <see cref="CardSameFilesRules"/>: where the files come from.</param>
/// <param name="Cards">Most shared files first.</param>
/// <param name="BusyFiles">Files left out because more than <see cref="CardConnectionsPolicy.BusyCards"/> cards changed them lately.</param>
/// <param name="Gap">One of <see cref="CardSameFilesGaps"/> when the record cannot answer, else null.</param>
public sealed record CardSameFiles(string Rule, IReadOnlyList<CardConnection> Cards, int BusyFiles, string? Gap);

public static class CardSameFilesRules
{
    /// <summary>The files of the recorded stops at the merge.</summary>
    public const string Stops = "stops";
    /// <summary>The source files of the card, changed on the integration branch between its start and its merge.</summary>
    public const string Time = "time";
}

public static class CardSameFilesGaps
{
    public const string NotStarted = "not-started";
    public const string NoFiles = "no-files";
    public const string NoMergeTime = "no-merge-time";
}

/// <summary>How a card of <c>Others</c> relates to this card.</summary>
public static class CardRelations
{
    public const string BlockedBy = "blockedBy";
    public const string Blocks = "blocks";
    public const string Related = "related";
    public const string Supersedes = "supersedes";
    public const string SupersededBy = "supersededBy";
    public const string FollowUpOf = "followUpOf";
    public const string FollowUp = "followUp";
    public const string RepairOf = "repairOf";
}
