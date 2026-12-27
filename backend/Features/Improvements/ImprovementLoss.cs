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
    /// <summary>Change of the minutes per card against the week before; null when one side is missing, also when the week before has no hours to compare with.</summary>
    double? ChangePercent,
    /// <summary>Up to three card keys with the largest share, largest first; empty for the group <c>run</c>.</summary>
    IReadOnlyList<string> Examples);

/// <summary>Waiting that is not a loss of the studio; both values are null without a stored list.</summary>
public sealed record ImprovementExcludedHours(double? Human, double? Dependency);

/// <summary>
/// The stored list of one project and day, and the response of
/// <c>GET /api/projects/{projectName}/improvements/losses</c>. The window is
/// the seven full UTC days up to 00:00 of <see cref="Day"/>.
/// </summary>
public sealed record ImprovementLossList(DateOnly? Day, IReadOnlyList<ImprovementLoss> Losses, ImprovementExcludedHours ExcludedHours,
    /// <summary>Cards that finished in the window; null without a list and in lists stored before AGT-5423.</summary>
    int? FinishedCards = null)
{
    /// <summary>The answer without a stored list.</summary>
    public static readonly ImprovementLossList Empty = new(null, [], new ImprovementExcludedHours(null, null));

    public string OverlapNote => "Extra rounds are part of the coding hours above.";
}
