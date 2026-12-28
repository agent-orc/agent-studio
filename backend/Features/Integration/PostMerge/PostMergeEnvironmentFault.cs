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

    private const int MaxNamedTests = 5;

    /// <summary>What the journal names for a signal: the canary or the host envelope, never another test.</summary>
    public static string SignalSubject(string signal)
        => signal == PostMergeEnvelopeSignals.HostEnvelopeUnavailable ? "host envelope" : TestEnvelope.CanaryName;

    /// <summary>The signal, the other failed tests of the receipt and the time of the signal, for the journal reason.</summary>
    public static string SignalDetail(PostMergeRunRecord run, string signal)
    {
        var others = (run.TestVerdicts ?? [])
            .Where(test => test.Attempts.Any(attempt => attempt.Result == PostMergeTestResults.Fail)).Select(test => test.Test)
            .Concat(run.Verdicts.Where(verdict => verdict.ExitCode != 0).SelectMany(verdict => verdict.FailedTests ?? []))
            .Concat(run.Failure?.FailingTests ?? [])
            .Concat((run.FurtherFailures ?? []).SelectMany(failure => failure.FailingTests))
            .Where(test => !TestEnvelope.CanaryFailed([test])).Distinct(StringComparer.Ordinal).ToArray();
        var tests = others.Length == 0 ? "none" : string.Join(", ", others.Take(MaxNamedTests))
            + (others.Length > MaxNamedTests ? $" and {others.Length - MaxNamedTests} more" : "");
        var time = SignalEndedAfter(run, signal) is { } ended
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"The first command with this signal ended after at least {ended.TotalSeconds:0} s of the run (sum of recorded command times)")
            : "time of the signal not recorded";
        return $"Signal: {signal}. Other failed tests: {tests}. {time}.";
    }

    /// <summary>
    /// Receipts carry command durations but no end times. Commands run in verdict order and the shards of
    /// one suite run together, so the sum is a lower bound: it omits preparation, waits and repeats. The host
    /// signal belongs to the terminal delivery, not to a command, so it has no recorded time.
    /// </summary>
    private static TimeSpan? SignalEndedAfter(PostMergeRunRecord run, string signal)
    {
        if (signal != PostMergeEnvelopeSignals.CanaryFailed) return null;
        // A canary that recovered on its repeat stands in the flaky tests of its command.
        static bool Signals(PostMergeCommandVerdict verdict)
            => TestEnvelope.CanaryFailed((verdict.FailedTests ?? []).Concat(verdict.FlakyTests ?? []));
        if (run.Verdicts.FirstOrDefault(Signals) is not { } first) return null;
        var together = first.SuiteId is null ? [first]
            : run.Verdicts.Where(verdict => verdict.SuiteId == first.SuiteId && Signals(verdict)).ToArray();
        var before = run.Verdicts.TakeWhile(verdict => verdict != first
                && (first.SuiteId is null || verdict.SuiteId != first.SuiteId))
            .GroupBy(verdict => verdict.SuiteId ?? "command:" + verdict.Command).ToArray();
        if (before.SelectMany(group => group).Concat(together).Any(verdict => verdict.DurationMs is null)) return null;
        return TimeSpan.FromMilliseconds(before.Sum(group => group.Max(verdict => verdict.DurationMs!.Value))
            + together.Min(verdict => verdict.DurationMs!.Value));
    }
}
