namespace AgentStudio.Improvements;

public static class ImprovementLossGroups
{
    public const string Run = "run";
    public const string Wait = "wait";
    public const string Rework = "rework";
}

/// <summary>One row of the list "where the time goes".</summary>
public sealed record ImprovementLoss(
    string Key,
    string Label,
    string Group,
    double Hours,
    /// <summary>Null when no card finished in the window.</summary>
    double? MinutesPerCard,
    /// <summary>The same figure of the seven days before.</summary>
    double? MinutesPerCardBefore,
    /// <summary>Change of the minutes per card against the week before; null when one side is missing or the week before is zero.</summary>
    double? ChangePercent,
    /// <summary>Up to three card keys with the largest share, largest first; empty for the group <c>run</c>.</summary>
    IReadOnlyList<string> Examples);

/// <summary>Waiting that is not a loss of the studio.</summary>
public sealed record ImprovementExcludedHours(double Human, double Dependency);

/// <summary>
/// The stored list of one project and day, and the response of
/// <c>GET /api/projects/{projectName}/improvements/losses</c>. The window is
/// <c>[Since, Until)</c>: seven full UTC days up to 00:00 of <see cref="Day"/>.
/// Without a stored list every value except the project and the note is empty.
/// </summary>
public sealed record ImprovementLossList(string ProjectId, string Project)
{
    public const string RunOverlapNote = "Extra rounds are part of the coding hours above.";

    public DateOnly? Day { get; init; }
    public DateTime? Since { get; init; }
    public DateTime? Until { get; init; }
    public DateTime? ComputedAt { get; init; }
    public int? FinishedCards { get; init; }
    public int? FinishedCardsBefore { get; init; }
    public IReadOnlyList<ImprovementLoss> Losses { get; init; } = [];
    public string OverlapNote { get; init; } = RunOverlapNote;
    public ImprovementExcludedHours? ExcludedHours { get; init; }
}
