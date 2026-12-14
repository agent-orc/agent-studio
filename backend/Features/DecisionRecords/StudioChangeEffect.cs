namespace AgentStudio.DecisionRecords;

/// <summary>The one outcome a watched change gets after its window (owner decision E56, AGT-4978).</summary>
public static class StudioChangeOutcomes
{
    public const string Better = "better";
    public const string Worse = "worse";
    public const string NoVisibleEffect = "no-visible-effect";
    public const string NotAttributable = "not-attributable";
}

/// <summary>Where the after-window of a change stands.</summary>
public static class StudioChangeEffectStates
{
    /// <summary>The window has not reached both 14 days and 20 affected runs yet.</summary>
    public const string Measuring = "measuring";
    /// <summary>Still open 60 days after the change; listed in the Organisation department's monthly report.</summary>
    public const string StillMeasuring = "still-measuring";
    public const string Closed = "closed";
}

/// <summary>How a figure moved against its week-to-week variation in the before-window.</summary>
public static class StudioEffectMovements
{
    public const string Better = "better";
    public const string Worse = "worse";
    public const string WithinVariation = "within-variation";
    /// <summary>A value is missing on either side, or the before-window has fewer than two weekly values.</summary>
    public const string Unknown = "unknown";
}

/// <summary>
/// What a change touches: <c>team</c> for team edits, hires and retirements, <c>instruction</c> for
/// prompts and skills (figures over the runs that used the version), <c>member</c> otherwise.
/// </summary>
public sealed record StudioEffectArea(string Level, string ObjectKind, string ObjectId,
    IReadOnlyList<string> TeamIds, IReadOnlyList<string> TeamMemberIds);

public sealed record StudioEffectWindow(DateTime StartUtc, DateTime EndUtc, int Runs);

/// <summary>One figure before and after, with the weekly values of the before-window its variation comes from.</summary>
public sealed record StudioEffectFigure(string Figure, string Label, string Unit, bool LowerIsBetter,
    double? Before, int BeforeBasis, double? After, int AfterBasis, IReadOnlyList<double?> BeforeWeeks,
    double? Variation, string Movement);

/// <summary>
/// Something else inside the window: another watched change (<c>change</c>), a platform deploy
/// (<c>platform</c>) or a model the affected runs used for the first time (<c>model</c>). Only another
/// watched change in the same area makes the outcome "not attributable".
/// </summary>
public sealed record StudioEffectOverlap(string Kind, DateTime AtUtc, string Label, string? DecisionId, bool SameArea);

/// <summary>
/// The measured effect of one change record (AGT-4978). It lives in the Studio API's own database
/// beside the decision record; a closed window is never computed again.
/// </summary>
public sealed record StudioChangeEffect(string DecisionId, DateTime ChangedAtUtc, StudioEffectArea Area,
    StudioEffectWindow Before, StudioEffectWindow After, string State, string? Outcome, string Reason,
    IReadOnlyList<StudioEffectFigure> Figures, IReadOnlyList<StudioEffectOverlap> Overlaps, DateTime ComputedAtUtc)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Closed => State == StudioChangeEffectStates.Closed;
}

/// <summary>The outcome as version histories, the decision log and the magazine list it.</summary>
public sealed record StudioChangeEffectSummary(string State, string? Outcome, DateTime AfterEndUtc, int AfterRuns);
