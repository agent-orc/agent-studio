using AgentStudio.OrchestrationDecisions;

namespace AgentStudio.Deploy;

/// <summary>AGT-5537: what the installation stores about new versions of Studio itself. Absent values keep their defaults.</summary>
public sealed record StudioVersionState
{
    public StudioVersionHold Hold { get; init; } = new(On: false);
    public IReadOnlyList<RefusedStudioVersion> Refused { get; init; } = [];
    public int VersionsPerDay { get; init; } = 3;
    public int DistanceHours { get; init; } = 3;
    public TimeOnly QuietFrom { get; init; } = new(21, 0);
    public TimeOnly QuietUntil { get; init; } = new(7, 0);

    /// <summary>The latest start by the Owner. It is valid for its commit only.</summary>
    public StudioVersionOwnerStart? Start { get; init; }

    /// <summary>The version the deploy service asked about last.</summary>
    public NextStudioVersion? Next { get; init; }

    /// <summary>What the Release manager wrote about a version for the message to the Owner, newest last.</summary>
    public IReadOnlyList<StudioVersionSummary> Summaries { get; init; } = [];

    internal StudioVersionLimits Limits => new(VersionsPerDay, TimeSpan.FromHours(DistanceHours), QuietFrom, QuietUntil);

    internal bool IsRefused(string commit) => Refused.Any(item => item.Commit == commit);
}

/// <param name="By">Who set the current value, on or off.</param>
/// <param name="OffAtUtc">When the hold was last turned off. Earlier ways back no longer count.</param>
public sealed record StudioVersionHold(bool On, string? By = null, string? ByName = null, DateTimeOffset? AtUtc = null,
    string? Reason = null, DateTimeOffset? OffAtUtc = null);

public sealed record RefusedStudioVersion(string Commit, string By, string? ByName, DateTimeOffset AtUtc, string? Reason);

public sealed record StudioVersionSummary(string Commit, string Text, string By, DateTimeOffset AtUtc);

public sealed record StudioVersionOwnerStart(string Commit, string By, string? ByName, DateTimeOffset AtUtc);

/// <param name="Id">Id of the deploy record.</param>
/// <param name="AtUtc">Start of the server switch, or the end of the attempt for a way back.</param>
public sealed record StudioVersionSwitch(string Id, DateTimeOffset AtUtc, bool WentBack);

/// <summary>A question of the deploy service, with the facts from <c>prepared.json</c> and its journal.</summary>
/// <param name="Attempt">Name of the preparation.</param>
/// <param name="Switches">Recent switches of the journal. They count even if their record never reached Studio.</param>
public sealed record StudioVersionQuestion(string Commit, string LiveCommit, string? Version, string? Attempt, bool HoldFile,
    IReadOnlyList<StudioVersionOwnerFact> OwnerFacts, IReadOnlyList<StudioVersionSwitch> Switches);

/// <param name="Cards">Keys of the cards on the version, or null when they cannot be read.</param>
/// <param name="CardsDetail">Why the cards are missing or incomplete.</param>
public sealed record NextStudioVersion(StudioVersionQuestion Question, IReadOnlyList<string>? Cards, string? CardsDetail,
    DateTimeOffset AskedAtUtc);
