using System.Text.RegularExpressions;

namespace AgentStudio.Benchmarks;

/// <summary>
/// Which screenshot path of a run the Benchmark board may read (AGT-5182).
/// A path is served only when it has the shape <see cref="BenchRunStore.WriteScreenshot"/>
/// writes and the run record lists it, so no other file of the run directory is reachable.
/// </summary>
internal static partial class BenchScreenshotPolicy
{
    internal static bool IsWellFormed(string path) => ScreenshotPath().IsMatch(path);

    internal static bool IsListed(BenchRun run, string path) =>
        IsWellFormed(path) && run.Phases?.Any(phase => phase.Screenshots?.Any(shot => shot.Path == path) == true) == true;

    [GeneratedRegex(@"^P[1-9]/round-[0-9]{1,4}-[0-9]{2,5}\.png$", RegexOptions.CultureInvariant)]
    private static partial Regex ScreenshotPath();
}
