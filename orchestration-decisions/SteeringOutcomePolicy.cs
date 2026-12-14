namespace AgentStudio.OrchestrationDecisions;

/// <summary>
/// GP-D9 B outcome rule of a Steering experiment. The host pins one revision
/// of it in the experiment receipt when the tested change is integrated, so a
/// later rule change never rewrites an open comparison.
/// </summary>
/// <param name="WindowDays">Length of each of the two adjacent windows.</param>
/// <param name="MinimumAttemptsPerArm">Eligible attempts each arm needs before it can support retain or revert.</param>
/// <param name="MinimumCoverage">Share of attempts that must be attributable by revision and measured for peak RSS.</param>
/// <param name="RatePoints">Allowed increase of the failure, timeout and red-verification rates (0.05 is five points).</param>
/// <param name="DurationRatio">Allowed relative increase of p95 duration and p95 admission wait.</param>
/// <param name="DurationSlackMs">Absolute slack added to the duration and admission comparison so a near-zero baseline cannot trip it.</param>
/// <param name="PeakRssRatio">Allowed relative increase of p95 peak process-tree RSS.</param>
/// <param name="PeakRssSlackBytes">Absolute slack added to the peak RSS comparison.</param>
/// <param name="ThroughputDropRatio">Allowed relative drop of passed attempts per day.</param>
/// <param name="MaximumExcludedHostShare">Share of trial attempts on hosts outside the pinned host cohort above which the arms are incomparable.</param>
/// <param name="DeploymentDeadlineDays">Days after integration within which a gate receipt must prove the declaration is in use.</param>
/// <param name="EvidenceGraceHours">Hours after the window end within which the receipts must cover the whole window.</param>
public sealed record SteeringOutcomeRule(
    string Version,
    int WindowDays,
    int MinimumAttemptsPerArm,
    double MinimumCoverage,
    double RatePoints,
    double DurationRatio,
    long DurationSlackMs,
    double PeakRssRatio,
    long PeakRssSlackBytes,
    double ThroughputDropRatio,
    double MaximumExcludedHostShare,
    int DeploymentDeadlineDays,
    int EvidenceGraceHours)
{
    /// <summary>The rule a new experiment pins. The tolerances repeat the stop criteria of the AGT-4716 card brief.</summary>
    public static SteeringOutcomeRule Current { get; } = new("gp-d9-b.1", WindowDays: 7, MinimumAttemptsPerArm: 30,
        MinimumCoverage: 0.9, RatePoints: 0.05, DurationRatio: 0.2, DurationSlackMs: 5_000, PeakRssRatio: 0.1,
        PeakRssSlackBytes: 64L << 20, ThroughputDropRatio: 0.25, MaximumExcludedHostShare: 0.1,
        DeploymentDeadlineDays: 7, EvidenceGraceHours: 24);
}

/// <summary>
/// One arm of the comparison. Denominators are eligible attempts: gate-stage
/// receipts of the pinned stage cohort on the pinned host cohort, attributed
/// to the arm by revision, without cancelled stages.
/// </summary>
/// <param name="Unattributed">Receipts in the arm's window whose revision could not be placed in either arm.</param>
/// <param name="ExcludedHosts">Attributed receipts on hosts outside the pinned host cohort.</param>
/// <param name="Failures">Eligible attempts whose stage did not pass.</param>
/// <param name="Timeouts">Execution and admission timeouts.</param>
/// <param name="AdmissionRefusals">Capacity refusals and admission timeouts.</param>
/// <param name="OomKills">Unsafe resource events: the kernel killed the stage.</param>
/// <param name="Hangs">Unsafe resource events: the stage ran out its execution budget.</param>
/// <param name="StageReds">Verification reds of the stage itself (outcome Failed).</param>
/// <param name="RedVerifications">Eligible attempts whose gate run as a whole was red.</param>
/// <param name="Passed">Eligible attempts whose stage passed; the throughput numerator.</param>
public sealed record SteeringArm(
    int Eligible, int Unattributed, int ExcludedHosts, int Failures, int Timeouts, int AdmissionRefusals,
    int OomKills, int Hangs, int StageReds, int RedVerifications, int Passed, int RssMeasured,
    long? P95PeakRssBytes, long? P95DurationMs, long? P95AdmissionMs, double Days)
{
    public static SteeringArm Empty(double days) => new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, null, null, null, days);

    public double Coverage => Eligible + Unattributed == 0 ? 0 : (double)Eligible / (Eligible + Unattributed);
    public double RssCoverage => Eligible == 0 ? 0 : (double)RssMeasured / Eligible;
    public double Rate(int count) => Eligible == 0 ? 0 : (double)count / Eligible;
    public double Throughput => Days <= 0 ? 0 : Passed / Days;
}

/// <param name="EvidenceReadable">The gate-stage receipts could be read for both windows.</param>
/// <param name="DeploymentEvidenced">A gate receipt of the cohort stage proves the declaration at the trial revision is in use.</param>
/// <param name="DeploymentOverdue">No such receipt arrived within the rule's deployment deadline.</param>
/// <param name="WindowElapsed">The trial window has ended.</param>
/// <param name="CoveredThroughWindowEnd">A receipt at or after the window end proves the ledger covers the whole window.</param>
/// <param name="GraceElapsed">The rule's evidence grace after the window end has passed.</param>
public sealed record SteeringOutcomeFacts(
    SteeringOutcomeRule Rule,
    bool EvidenceReadable,
    bool DeploymentEvidenced,
    bool DeploymentOverdue,
    bool WindowElapsed,
    bool CoveredThroughWindowEnd,
    bool GraceElapsed,
    SteeringArm Baseline,
    SteeringArm Trial);

public enum SteeringOutcomeVerdict
{
    /// <summary>The comparison is not complete yet; nothing changes.</summary>
    Wait,

    /// <summary>An attributable safety or verification regression; contain immediately and request the revert.</summary>
    Stop,

    /// <summary>Comparable windows show a regression beyond a tolerance; request the revert.</summary>
    Revert,

    /// <summary>Comparable windows stay within every tolerance; keep the change.</summary>
    Retain,

    /// <summary>The evidence cannot support retain or revert; keep the change and the evidence visible.</summary>
    Inconclusive,
}

public sealed record SteeringOutcomeDecision(SteeringOutcomeVerdict Verdict, string Reason,
    IReadOnlyList<string> Regressions, bool Improved);

public static class SteeringOutcomeReasons
{
    public const string DeploymentPending = "deployment-pending";
    public const string DeploymentUnproven = "deployment-unproven";
    public const string EvidenceMissing = "evidence-missing";
    public const string EvidencePending = "evidence-pending";
    public const string EvidenceStale = "evidence-stale";
    public const string WindowOpen = "window-open";
    public const string NewUnsafeResourceEvent = "new-unsafe-resource-event";
    public const string NewVerificationFailure = "new-verification-failure";
    public const string StopCriterionBreached = "stop-criterion-breached";
    public const string SampleTooSmall = "sample-too-small";
    public const string CoverageTooLow = "coverage-too-low";
    public const string CohortIncomparable = "cohort-incomparable";
    public const string MeasuredRegression = "measured-regression";
    public const string Improved = "improved";
    public const string WithinTolerance = "within-tolerance";
}

/// <summary>
/// GP-D9 B outcome rule of the Steering team member: a canary, then adjacent
/// baseline and trial windows with predeclared tolerances. An attributable
/// safety or verification regression stops the trial at once. Anything the
/// evidence cannot carry stays inconclusive instead of being read as a result.
/// </summary>
public static class SteeringOutcomePolicy
{
    public static IReadOnlyList<string> Denominators(SteeringOutcomeRule rule) =>
    [
        "Eligible attempt: one gate-stage receipt of a pinned cohort stage on a pinned cohort host, without cancelled stages.",
        "Baseline arm: eligible attempts in the " + rule.WindowDays + " days before the deployment receipt whose revision does not contain the trial revision.",
        "Trial arm: eligible attempts in the " + rule.WindowDays + " days from the deployment receipt whose revision contains the trial revision.",
        "Rates divide by eligible attempts; coverage divides eligible attempts by attempts with a known revision relation and peak RSS samples by eligible attempts.",
        "Throughput: passed eligible attempts per day of the window.",
    ];

    public static IReadOnlyList<string> StopRules(SteeringOutcomeRule rule) =>
    [
        "Stop when the trial arm has an OOM kill or execution timeout of a cohort stage and the baseline arm had none of that kind.",
        "Stop when the trial arm has a verification red (outcome Failed) of a cohort stage and the baseline arm had none.",
        $"Stop when trial failures exceed the baseline failure rate plus {Points(rule.RatePoints)} points over at least {rule.MinimumAttemptsPerArm} attempts.",
        $"Revert when, over comparable windows, the failure, timeout or red-verification rate rises by more than {Points(rule.RatePoints)} points, "
            + $"p95 duration or p95 admission wait by more than {Percent(rule.DurationRatio)} percent plus {rule.DurationSlackMs} ms, "
            + $"p95 peak RSS by more than {Percent(rule.PeakRssRatio)} percent, or throughput drops by more than {Percent(rule.ThroughputDropRatio)} percent.",
        $"Inconclusive with fewer than {rule.MinimumAttemptsPerArm} eligible attempts per arm, coverage below {Percent(rule.MinimumCoverage)} percent, "
            + $"more than {Percent(rule.MaximumExcludedHostShare)} percent of trial attempts outside the host cohort, missing or stale receipts, "
            + $"or no deployment receipt within {rule.DeploymentDeadlineDays} days.",
    ];

    public static SteeringOutcomeDecision Decide(SteeringOutcomeFacts facts)
    {
        var rule = facts.Rule;
        if (!facts.DeploymentEvidenced)
            return facts.DeploymentOverdue
                ? Result(SteeringOutcomeVerdict.Inconclusive, SteeringOutcomeReasons.DeploymentUnproven)
                : Result(SteeringOutcomeVerdict.Wait, SteeringOutcomeReasons.DeploymentPending);
        if (!facts.EvidenceReadable)
            return facts.GraceElapsed
                ? Result(SteeringOutcomeVerdict.Inconclusive, SteeringOutcomeReasons.EvidenceMissing)
                : Result(SteeringOutcomeVerdict.Wait, SteeringOutcomeReasons.EvidenceMissing);

        var (baseline, trial) = (facts.Baseline, facts.Trial);
        if (trial.OomKills > 0 && baseline.OomKills == 0 || trial.Hangs > 0 && baseline.Hangs == 0)
            return Result(SteeringOutcomeVerdict.Stop, SteeringOutcomeReasons.NewUnsafeResourceEvent);
        if (trial.StageReds > 0 && baseline.StageReds == 0)
            return Result(SteeringOutcomeVerdict.Stop, SteeringOutcomeReasons.NewVerificationFailure);
        // While the window is open, a failure count the full arm could no longer absorb stops the trial early.
        if (!facts.WindowElapsed && Sufficient(rule, baseline) && trial.Failures >
            (baseline.Rate(baseline.Failures) + rule.RatePoints) * Math.Max(rule.MinimumAttemptsPerArm, trial.Eligible))
            return Result(SteeringOutcomeVerdict.Stop, SteeringOutcomeReasons.StopCriterionBreached);

        if (!facts.WindowElapsed) return Result(SteeringOutcomeVerdict.Wait, SteeringOutcomeReasons.WindowOpen);
        if (!facts.CoveredThroughWindowEnd)
            return facts.GraceElapsed
                ? Result(SteeringOutcomeVerdict.Inconclusive, SteeringOutcomeReasons.EvidenceStale)
                : Result(SteeringOutcomeVerdict.Wait, SteeringOutcomeReasons.EvidencePending);
        if (baseline.Eligible < rule.MinimumAttemptsPerArm || trial.Eligible < rule.MinimumAttemptsPerArm)
            return Result(SteeringOutcomeVerdict.Inconclusive, SteeringOutcomeReasons.SampleTooSmall);
        if (!Sufficient(rule, baseline) || !Sufficient(rule, trial))
            return Result(SteeringOutcomeVerdict.Inconclusive, SteeringOutcomeReasons.CoverageTooLow);
        var attributedTrial = trial.Eligible + trial.ExcludedHosts;
        if (attributedTrial > 0 && (double)trial.ExcludedHosts / attributedTrial > rule.MaximumExcludedHostShare)
            return Result(SteeringOutcomeVerdict.Inconclusive, SteeringOutcomeReasons.CohortIncomparable);

        var regressions = Regressions(rule, baseline, trial);
        var improved = trial.Rate(trial.Failures) < baseline.Rate(baseline.Failures);
        return regressions.Count > 0
            ? new(SteeringOutcomeVerdict.Revert, SteeringOutcomeReasons.MeasuredRegression, regressions, improved)
            : new(SteeringOutcomeVerdict.Retain,
                improved ? SteeringOutcomeReasons.Improved : SteeringOutcomeReasons.WithinTolerance, [], improved);
    }

    private static bool Sufficient(SteeringOutcomeRule rule, SteeringArm arm)
        => arm.Eligible >= rule.MinimumAttemptsPerArm && arm.Coverage >= rule.MinimumCoverage
           && arm.RssCoverage >= rule.MinimumCoverage;

    private static IReadOnlyList<string> Regressions(SteeringOutcomeRule rule, SteeringArm baseline, SteeringArm trial)
    {
        var found = new List<string>();
        void Rate(string metric, int before, int after)
        {
            if (trial.Rate(after) > baseline.Rate(before) + rule.RatePoints) found.Add(metric);
        }
        void Above(string metric, long? before, long? after, double ratio, long slack)
        {
            if (before is { } b && after is { } a && a > b * (1 + ratio) + slack) found.Add(metric);
        }

        Rate("failure-rate", baseline.Failures, trial.Failures);
        Rate("timeout-rate", baseline.Timeouts, trial.Timeouts);
        Rate("red-verification-rate", baseline.RedVerifications, trial.RedVerifications);
        Above("p95-duration", baseline.P95DurationMs, trial.P95DurationMs, rule.DurationRatio, rule.DurationSlackMs);
        Above("p95-admission-wait", baseline.P95AdmissionMs, trial.P95AdmissionMs, rule.DurationRatio, rule.DurationSlackMs);
        Above("p95-peak-rss", baseline.P95PeakRssBytes, trial.P95PeakRssBytes, rule.PeakRssRatio, rule.PeakRssSlackBytes);
        if (trial.Throughput < baseline.Throughput * (1 - rule.ThroughputDropRatio)) found.Add("throughput");
        return found;
    }

    private static SteeringOutcomeDecision Result(SteeringOutcomeVerdict verdict, string reason) => new(verdict, reason, [], false);

    private static string Points(double value) => (value * 100).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

    private static string Percent(double value) => Points(value);
}

public enum SteeringRevertAction
{
    /// <summary>Open the one revert card through the same scoped card path.</summary>
    Request,

    /// <summary>The revert card already exists; a repeated request changes nothing.</summary>
    Coalesce,

    /// <summary>Record the reason and change nothing.</summary>
    Hold,

    /// <summary>The restored revision is integrated and verified green; the experiment is reverted.</summary>
    Close,
}

/// <param name="Admitted">The live grant admits the revert card for the tested paths at the current revision.</param>
/// <param name="RevertTargetKnown">The experiment receipt names the last known green declaration.</param>
/// <param name="HistoryReadable">The project history since the revert target could be read.</param>
/// <param name="InterveningEdit">A commit other than the tested change edited a tested path and the Owner has not reconciled it.</param>
/// <param name="RedTip">The integration tip is red, so the existing red-tip recovery owns restoring the line.</param>
/// <param name="RevertCardState">The lane of the revert card, or null when none exists.</param>
/// <param name="RevertDelivered">The revert card completed with an integrated delivery.</param>
/// <param name="Restored">The tested paths at the restored revision equal the revert target.</param>
/// <param name="RestoredVerified">A green verification receipt covers the restored revision.</param>
public sealed record SteeringRevertFacts(
    bool Admitted,
    bool RevertTargetKnown,
    bool HistoryReadable,
    bool InterveningEdit,
    bool RedTip,
    string? RevertCardState,
    bool RevertDelivered,
    bool Restored,
    bool RestoredVerified);

public sealed record SteeringRevertDecision(SteeringRevertAction Action, string Reason);

public static class SteeringRevertReasons
{
    public const string RevertRequested = "revert-requested";
    public const string RevertInDelivery = "revert-in-delivery";
    public const string RevertNotIntegrated = "revert-not-integrated";
    public const string RevertCardClosed = "revert-card-closed";
    public const string RestoredDeclarationMismatch = "restored-declaration-mismatch";
    public const string RestoredVerificationPending = "restored-verification-pending";
    public const string RestoredVerified = "restored-verified";
    public const string RestoredElsewhere = "restored-elsewhere";
    public const string RevertTargetUnknown = "revert-target-unknown";
    public const string HistoryUnavailable = "history-unavailable";
    public const string InterveningEdit = "intervening-edit";
    public const string RedTipRecoveryOwns = "red-tip-recovery-owns";
    public const string NotAdmitted = "not-admitted";
}

/// <summary>
/// The revert path of a stopped or regressed Steering experiment. One revert
/// card per experiment goes through the ordinary reviewed and gated path. A
/// newer human edit of a tested path holds the revert until the Owner
/// reconciles it, and a red integration tip leaves the line with the existing
/// red-tip recovery. The experiment closes only when the restored revision is
/// integrated and a green verification receipt covers it.
/// </summary>
public static class SteeringRevertPolicy
{
    public static SteeringRevertDecision Decide(SteeringRevertFacts facts)
    {
        if (facts.RevertCardState is { } lane)
        {
            if (lane == TaskStates.Completed) return Delivered(facts);
            return SteeringCardPolicy.IsOpen(lane)
                ? new(SteeringRevertAction.Coalesce, SteeringRevertReasons.RevertInDelivery)
                : Hold(SteeringRevertReasons.RevertCardClosed);
        }

        // Someone else, for example the red-tip recovery or a person, already restored and verified the declaration.
        if (facts.Restored && facts.RestoredVerified) return new(SteeringRevertAction.Close, SteeringRevertReasons.RestoredElsewhere);
        if (!facts.RevertTargetKnown) return Hold(SteeringRevertReasons.RevertTargetUnknown);
        if (facts.RedTip) return Hold(SteeringRevertReasons.RedTipRecoveryOwns);
        if (!facts.HistoryReadable) return Hold(SteeringRevertReasons.HistoryUnavailable);
        if (facts.InterveningEdit) return Hold(SteeringRevertReasons.InterveningEdit);
        return facts.Admitted
            ? new(SteeringRevertAction.Request, SteeringRevertReasons.RevertRequested)
            : Hold(SteeringRevertReasons.NotAdmitted);
    }

    private static SteeringRevertDecision Delivered(SteeringRevertFacts facts)
    {
        if (!facts.RevertDelivered) return Hold(SteeringRevertReasons.RevertNotIntegrated);
        if (!facts.Restored) return Hold(SteeringRevertReasons.RestoredDeclarationMismatch);
        return facts.RestoredVerified
            ? new(SteeringRevertAction.Close, SteeringRevertReasons.RestoredVerified)
            : Hold(SteeringRevertReasons.RestoredVerificationPending);
    }

    private static SteeringRevertDecision Hold(string reason) => new(SteeringRevertAction.Hold, reason);
}
