namespace AgentStudio.TaskServer.Contracts;

/// <summary>
/// The <c>testSuites[].category</c> values. Post-merge scheduling reads
/// <see cref="Base"/>, <see cref="Routine"/>, <see cref="MergeWindow"/> and
/// <see cref="Nightly"/>; it never selects the others.
/// </summary>
public static class ProjectTestSuiteCategories
{
    /// <summary>
    /// A small fixed set that answers "does the product still start and do its
    /// main paths work" (AGT-3966). Every merge-window run executes it; it must
    /// finish within about ten minutes on the run host.
    /// </summary>
    public const string Base = "base";

    /// <summary>A suite that a merge window selects when its area changed, and that the nightly run always executes.</summary>
    public const string Routine = "routine";

    /// <summary>A check selected by a matching repository merge-window rule.</summary>
    public const string MergeWindow = "merge-window";

    /// <summary>
    /// A suite that runs only in the nightly run, after the routine suites. Card
    /// checks, merge windows and the release check never select it.
    /// </summary>
    public const string Nightly = "nightly";

    /// <summary>Every category a project definition may declare.</summary>
    public static readonly IReadOnlyList<string> All =
        [Base, Routine, MergeWindow, Nightly, "release", "machine-bound", "guard", "unit", "e2e"];
}
