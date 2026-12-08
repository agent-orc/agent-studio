namespace AgentStudio.Deploy;

// AGT-4785 (E19 of the "Dokumente und Ziele" concept): the product state of a
// card, a document or a repository file, derived from delivery and never set
// by hand. Wire names are documented in docs/system/contracts/product-state.md.

/// <summary>How far the latest version of an object has reached.</summary>
public static class ProductStates
{
    /// <summary>A card that is not on the integration branch yet.</summary>
    public const string Planned = "planned";
    /// <summary>On the integration branch and in no release.</summary>
    public const string OnDevelop = "on-develop";
    /// <summary>In a release that runs in no environment.</summary>
    public const string Released = "released";
    /// <summary>Runs in at least one environment.</summary>
    public const string Live = "live";
    /// <summary>A card that finished without an integrated delivery, such as a concept or research card.</summary>
    public const string NoDelivery = "no-delivery";
    /// <summary>The facts cannot say: an unknown card, an untracked path, or unreadable history.</summary>
    public const string Unknown = "unknown";

    /// <summary>Delivery order; -1 for states outside it.</summary>
    public static int Rank(string state) => state switch
    {
        Planned => 0,
        OnDevelop => 1,
        Released => 2,
        Live => 3,
        _ => -1,
    };
}

/// <summary>What one environment runs of an object.</summary>
public static class ProductEnvironmentStates
{
    /// <summary>The latest version runs there.</summary>
    public const string Live = "live";
    /// <summary>An older version runs there; the object changed after that release.</summary>
    public const string Older = "older";
    /// <summary>Some, not all, cards of a document run there.</summary>
    public const string Partial = "partial";
    public const string NotDeployed = "not-deployed";
    public const string Deploying = "deploying";
    public const string Failed = "failed";
    public const string RolledBack = "rolled-back";
    public const string Unknown = "unknown";
}

/// <summary>
/// One deploy release and the product version it carries: <c>VERSION</c> at
/// the release commit, the nearest <c>v*</c> tag the commit contains and how
/// many commits it is past that tag (0: the release is the tagged product
/// release).
/// </summary>
public sealed record ProductRelease(string Id, string Version, string CommitSha, DateTime CreatedAtUtc,
    string? ProductVersion, string? ProductTag, int? CommitsAfterTag);

/// <param name="CurrentRelease">The release that runs there now, or null.</param>
/// <param name="LiveSinceUtc">When <paramref name="CurrentRelease"/> went live there.</param>
public sealed record ProductEnvironment(string Id, string Name, string Kind, int Order,
    ProductRelease? CurrentRelease, DateTime? LiveSinceUtc);

/// <param name="Planned">The card, or a card of the document, names this environment as planned.</param>
public sealed record ProductEnvironmentState(string EnvironmentId, string Name, string Kind, string State,
    ProductRelease? Release, DateTime? SinceUtc, bool Planned)
{
    /// <summary>Documents: how many of the counted cards are live there.</summary>
    public int? LiveCount { get; init; }
    /// <summary>Documents: how many cards count (planned to live).</summary>
    public int? Total { get; init; }
}

public sealed record ProductChange(string Sha, DateTime AtUtc);

public sealed record ProductStateCounts(int Planned, int OnDevelop, int Released, int Live, int NoDelivery,
    int Unknown);

/// <summary>
/// The product state of one object. <see cref="Release"/> is the earliest
/// release that contains the latest version (states released and live); for
/// a changed object it is the newest release with an older version.
/// <see cref="ChangedAfterRelease"/> marks an object whose older version is
/// released or live while its latest change is in no release.
/// </summary>
/// <param name="Kind"><c>card</c>, <c>file</c> or <c>document</c>.</param>
/// <param name="PlannedNotDeployed">Planned environments that do not run the object yet.</param>
public sealed record ProductStateEntry(string Subject, string Kind, string State, ProductRelease? Release,
    bool ChangedAfterRelease, IReadOnlyList<ProductEnvironmentState> Environments,
    IReadOnlyList<string> PlannedNotDeployed)
{
    /// <summary>Files: the last commit on the integration branch that changed the path.</summary>
    public ProductChange? LastChange { get; init; }
    public string? Title { get; init; }
    /// <summary>Documents: the document key and entry page.</summary>
    public string? Key { get; init; }
    public string? EntryPath { get; init; }
    /// <summary>Documents: cards per state.</summary>
    public ProductStateCounts? Counts { get; init; }
    /// <summary>Documents: the state of each card.</summary>
    public IReadOnlyList<ProductStateEntry>? Cards { get; init; }
    /// <summary>Documents: the state of the page and its <c>workbench.json</c>.</summary>
    public IReadOnlyList<ProductStateEntry>? Files { get; init; }
}

public static class ProductStateAvailability
{
    public const string Complete = "complete";
    /// <summary>Some facts were unreadable; affected entries say unknown.</summary>
    public const string Partial = "partial";
    /// <summary>The first background read of the project has not finished.</summary>
    public const string Warming = "warming";
    public const string Unavailable = "unavailable";
}

/// <summary>
/// <c>GET /api/product-state</c>. <see cref="Releases"/> lists the deploy
/// releases newest first with their product version, the mapping between
/// deploy release versions and product versions.
/// </summary>
public sealed record ProductStateResponse(string Project, string Availability, string? Detail,
    DateTime? ComputedAtUtc, string? Branch, string? Tip, IReadOnlyList<ProductEnvironment> Environments,
    IReadOnlyList<ProductRelease> Releases, IReadOnlyList<ProductStateEntry> Cards,
    IReadOnlyList<ProductStateEntry> Documents, IReadOnlyList<ProductStateEntry> Paths);
