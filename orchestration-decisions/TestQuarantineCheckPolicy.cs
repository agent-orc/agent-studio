using AgentStudio.TaskServer.Contracts;

namespace AgentStudio.OrchestrationDecisions;

/// <summary>
/// One active held quarantine. <see cref="CoveringRuns"/> are the last two covering runs, oldest first,
/// as <see cref="TestQuarantineLifecyclePolicy.LiftRefusal"/> reads them.
/// </summary>
public sealed record HeldQuarantineCheckFacts(string QuarantineId, string Test,
    IReadOnlyList<RedTestLiftRun> CoveringRuns, bool TipContainsRepair);

/// <summary>What the project's develop check does now, for the newest develop tip.</summary>
public sealed record DevelopCheckFacts(bool RunActive, bool WindowPending, bool CheckQueued, bool DevelopStopped,
    bool UsesPostMergeRuns, int RequestsForTip, bool EvidenceCurrent);

/// <summary>
/// AGT-5683: when Studio itself asks for the develop check that a held quarantine still needs. The rule
/// that lifts a quarantine stays <see cref="TestQuarantineLifecyclePolicy.LiftRefusal"/>.
/// </summary>
public static class TestQuarantineCheckPolicy
{
    /// <summary>Requests per project and tip, however many quarantines they serve and however they end.</summary>
    public const int MaximumRequestsPerTip = 2;

    /// <summary>The green check a hold waits for: 1, 2, or null when two passes already prove the repair.</summary>
    public static int? AwaitedCheck(IReadOnlyList<RedTestLiftRun> coveringRuns)
        => TestQuarantineLifecyclePolicy.LiftRefusal(owner: false, coveringRuns) is null ? null
            : coveringRuns.LastOrDefault() is { Result: RedTestResult.Pass, StandardEnvelope: true, ContainsRepairIntegration: true }
                ? 2 : 1;

    /// <summary>
    /// The quarantines that one fresh run of the tip serves; empty when none is to be requested. A test
    /// that failed again with its repair needs a new repair, not a new check. A run without a usable
    /// result proves nothing, so the check may be asked for again within the bound.
    /// </summary>
    public static IReadOnlyList<HeldQuarantineCheckFacts> Request(DevelopCheckFacts develop,
        IReadOnlyList<HeldQuarantineCheckFacts> held)
        => develop is { RunActive: false, WindowPending: false, CheckQueued: false, DevelopStopped: false,
                UsesPostMergeRuns: true, EvidenceCurrent: true, RequestsForTip: < MaximumRequestsPerTip }
            ? held.Where(item => item.TipContainsRepair && AwaitedCheck(item.CoveringRuns) is not null
                && !FailedWithRepair(item.CoveringRuns)).ToArray()
            : [];

    /// <summary>A queued check can serve a hold only on a tip with its repair.</summary>
    public static bool Requested(PostMergeProjectState state, PostMergeQuarantineCheck check)
    {
        // Match the check that PostMergeVerification.ForPlacement will place first.
        if (state.NightlyRequiredTipSha is { } nightly) return check.RepairTips.Contains(nightly);
        if (state.FreshRun is { } fresh)
        {
            if (!check.RepairTips.Contains(state.PendingWindow?.TipSha ?? fresh.TipSha)) return false;
            var request = state.QuarantineCheckRequests.LastOrDefault(item =>
                item.TipSha == fresh.TipSha && item.RequestedAtUtc == fresh.RequestedAtUtc);
            return request is null || request.QuarantineIds.Contains(check.QuarantineId);
        }

        return state.PendingWindow is { } window && WindowPending(window) && check.RepairTips.Contains(window.TipSha);
    }

    /// <summary>The sentence a held card shows about the check it waits for.</summary>
    public static string Describe(int? awaitedCheck, bool repairInTip, bool running, bool requested)
        => awaitedCheck is null ? "Both green develop checks passed; the hold ends at its next evaluation."
            : $"Awaits the {(awaitedCheck == 2 ? "second" : "first")} of two green develop checks; "
                + (!repairInTip ? "the repair is not in the newest develop tip."
                    : running ? "it is running." : requested ? "it is requested." : "it is not requested.");

    /// <summary>
    /// Whether an observed window waits to run. A host also reports a tip that did not move; that
    /// observation has no opening time and starts nothing.
    /// </summary>
    public static bool WindowPending(PostMergeWindowObservation? window) => window?.OpenedAtUtc is not null;

    private static bool FailedWithRepair(IReadOnlyList<RedTestLiftRun> coveringRuns)
        => coveringRuns.LastOrDefault() is { Result: RedTestResult.Fail, StandardEnvelope: true, ContainsRepairIntegration: true };
}
