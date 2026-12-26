using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.Integration;

/// <summary>
/// AGT-4760: the environment facts of a post-merge receipt. A red measurement that did not run in
/// the reference envelope, or whose envelope canary failed, is stored as inconclusive environment
/// evidence before triage reads it, so it can never stop the develop line.
/// </summary>
internal static class PostMergeEnvironmentFault
{
    public static bool EnvelopeUnavailable(PostMergeRunRecord run)
        => !MonolithTransitionAdapter.PostMergeProvidesReferenceEnvelope(run.Envelope?.CgroupKind);

    public static bool CanaryFailed(PostMergeRunRecord run)
        => run.EnvelopeCanaryPassed == false
           || run.Verdicts.Any(verdict => verdict.ExitCode != 0 && TestEnvelope.CanaryFailed(verdict.FailedTests ?? []))
           || (run.TestVerdicts ?? []).Any(test => TestEnvelope.CanaryFailed([test.Test])
               && test.Attempts.Any(attempt => attempt.Result == PostMergeTestResults.Fail))
           || TestEnvelope.CanaryFailed(run.Failure?.FailingTests ?? []);

    public static bool Evident(PostMergeRunRecord run) => EnvelopeUnavailable(run) || CanaryFailed(run);

    /// <summary>
    /// Deterministic, so a runner that delivers the same terminal receipt again after a restart
    /// produces the same stored receipt and the duplicate check in the store still matches.
    /// </summary>
    public static PostMergeRunRecord Normalize(PostMergeRunRecord run)
    {
        if (run.Status is not ("red" or "inconclusive")) return run;
        if (MonolithTransitionAdapter.PostMergeMemoryFailure(run) is { } reason)
            return run with { Status = "inconclusive", Reason = reason };
        var unavailable = EnvelopeUnavailable(run);
        var canary = CanaryFailed(run);
        if (!unavailable && !canary) return run;
        var status = MonolithTransitionAdapter.PostMergeTerminalStatus(run.Status, unavailable, canary);
        return run with
        {
            Status = status,
            Reason = status == run.Status ? run.Reason
                : MonolithTransitionAdapter.PostMergeEnvironmentReason(unavailable, canary),
            EnvelopeCanaryPassed = canary ? false : run.EnvelopeCanaryPassed,
            FingerprintMatchesReference = unavailable ? false : run.FingerprintMatchesReference,
        };
    }
}
