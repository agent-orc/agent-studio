namespace AgentStudio.OrchestrationDecisions;

/// <summary>
/// One path of a rename-aware tree diff. <paramref name="Status"/> is Git's
/// raw status letter with an optional score (<c>A</c>, <c>M</c>, <c>D</c>,
/// <c>T</c>, <c>R100</c>, <c>C075</c>). A rename or copy also names its source.
/// </summary>
public sealed record SteeringPathChange(string Status, string Path, string? OldPath, int RemovedLines, bool Binary);

/// <param name="AuthorityCurrent">The card's Steering activation, grant and scope are still live.</param>
/// <param name="AllowedPaths">The exact repository paths the current grant authorizes.</param>
/// <param name="Changes">The delivery's changes against its merge base, or null when they could not be read.</param>
public sealed record SteeringDiffFacts(
    bool AuthorityCurrent,
    IReadOnlyList<string> AllowedPaths,
    IReadOnlyList<SteeringPathChange>? Changes);

public enum SteeringDiffOutcome
{
    Admit,

    /// <summary>Within scope, but the change can act beyond its paths. A person must review it.</summary>
    AdmitWithHumanReview,

    Refuse,
}

public sealed record SteeringDiffVerdict(
    SteeringDiffOutcome Outcome,
    string Reason,
    IReadOnlyList<string> OutOfScope,
    IReadOnlyList<string> IndirectEffects);

public static class SteeringDiffReasons
{
    public const string WithinScope = "within-scope";
    public const string IndirectEffects = "indirect-effects";
    public const string AuthorityNotCurrent = "steering-authority-not-current";
    public const string DiffUnavailable = "diff-unavailable";
    public const string PathsOutsideScope = "paths-outside-scope";
}

/// <summary>
/// The authorized-diff rule of a Steering card, applied before review and
/// again before integration. Both sides of a rename or copy and every deleted
/// path must lie inside the grant. Script changes, deletions, renames, type
/// changes, binary files and removed declaration lines are indirect effects
/// that a person reviews.
/// </summary>
public static class SteeringDiffPolicy
{
    public const string DeclarationPath = ".agent-studio/project.yml";

    public static SteeringDiffVerdict Evaluate(SteeringDiffFacts facts)
    {
        if (!facts.AuthorityCurrent)
            return new(SteeringDiffOutcome.Refuse, SteeringDiffReasons.AuthorityNotCurrent, [], []);
        if (facts.Changes is not { } changes)
            return new(SteeringDiffOutcome.Refuse, SteeringDiffReasons.DiffUnavailable, [], []);

        var allowed = facts.AllowedPaths.ToHashSet(StringComparer.Ordinal);
        var outside = changes
            .SelectMany(change => new[] { change.Path, change.OldPath })
            .OfType<string>()
            .Where(path => !allowed.Contains(path))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (outside.Length > 0)
            return new(SteeringDiffOutcome.Refuse, SteeringDiffReasons.PathsOutsideScope, outside, []);

        var indirect = changes.SelectMany(Indirect).Distinct(StringComparer.Ordinal).ToArray();
        return indirect.Length > 0
            ? new(SteeringDiffOutcome.AdmitWithHumanReview, SteeringDiffReasons.IndirectEffects, [], indirect)
            : new(SteeringDiffOutcome.Admit, SteeringDiffReasons.WithinScope, [], []);
    }

    private static IEnumerable<string> Indirect(SteeringPathChange change)
    {
        var kind = change.Status.Length == 0 ? ' ' : char.ToUpperInvariant(change.Status[0]);
        if (kind == 'D') yield return "deleted " + change.Path;
        if (kind is 'R' or 'C') yield return (kind == 'R' ? "renamed " : "copied ") + change.OldPath + " to " + change.Path;
        if (kind == 'T') yield return "type changed " + change.Path;
        if (change.Binary) yield return "binary " + change.Path;
        if (kind != 'D' && change.Path.EndsWith(".sh", StringComparison.Ordinal)) yield return "script " + change.Path;
        if (change.Path == DeclarationPath && change.RemovedLines > 0)
            yield return "declaration lines removed " + change.Path;
    }
}
