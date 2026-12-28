using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Integration;

/// <summary>Which recorded after-merge runs prove a green commit. Pure; the newest run comes first.</summary>
internal static class PostMergeGreenRunPolicy
{
    internal static IEnumerable<PostMergeRunRecord> GreenRuns(IReadOnlyList<PostMergeRunRecord> runs)
        => runs.Where(run => run.Status == "green" && run.FinishedAtUtc.HasValue && !run.HasMissingEnvelopeEvidence())
            .Reverse();

    /// <summary>
    /// AGT-5490: the green runs that left out no suite. A run without a selection
    /// is older than suite selection and ran every suite.
    /// </summary>
    internal static IReadOnlyList<TaskFullCheck> FullChecks(IReadOnlyList<PostMergeRunRecord> runs)
        => GreenRuns(runs).Where(run => run.SuiteSelection is not { OmittedSuites.Count: > 0 })
            .Select(run => new TaskFullCheck(run.Id, run.TipSha, run.FinishedAtUtc!.Value)).ToArray();
}
