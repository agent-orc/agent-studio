namespace AgentStudio.Deploy;

/// <summary>
/// AGT-5585: how sure the live version of a project has to be while quick changes
/// are open, in percent. Below the goal the next full check comes first; below
/// the hold line the next quick change waits.
/// </summary>
public sealed record QuickChangeLimits(int Goal, int HoldLine)
{
    public const int DefaultGoal = 95;
    public const int DefaultHoldLine = 90;
    public const int Lowest = 50;
    public const int Highest = 99;

    /// <summary>Owner decision of 28.12.2026: 90 to 95 percent is sure enough for a Beta.</summary>
    public static QuickChangeLimits Default { get; } = new(DefaultGoal, DefaultHoldLine);

    /// <summary>Why the two values cannot be used together; null when they can.</summary>
    public string? Refusal()
        => Goal is < Lowest or > Highest || HoldLine is < Lowest or > Highest
            ? $"The goal and the hold line of quick changes must be between {Lowest} and {Highest} percent."
            : HoldLine >= Goal ? "The hold line of quick changes must be lower than the goal." : null;

    /// <summary>A missing value means its default. A stored pair that cannot be used means both defaults.</summary>
    public static QuickChangeLimits Effective(int? goal, int? holdLine)
    {
        var limits = new QuickChangeLimits(goal ?? Default.Goal, holdLine ?? Default.HoldLine);
        return limits.Refusal() is null ? limits : Default;
    }
}
