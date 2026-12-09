using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

public sealed class SteeringOutcomePolicyTests
{
    private static readonly SteeringOutcomeRule Rule = SteeringOutcomeRule.Current;

    // 40 eligible attempts, 4 failures (10%), complete coverage, no unsafe events of the trial's kinds.
    private static readonly SteeringArm Baseline = new(Eligible: 40, Unattributed: 0, ExcludedHosts: 0, Failures: 4,
        Timeouts: 1, AdmissionRefusals: 0, OomKills: 3, Hangs: 1, StageReds: 0, RedVerifications: 4, Passed: 36,
        RssMeasured: 40, P95PeakRssBytes: 10L << 30, P95DurationMs: 300_000, P95AdmissionMs: 10_000, Days: 7);

    private static readonly SteeringArm Trial = Baseline with { Failures = 1, OomKills = 1, Timeouts = 0, Hangs = 0,
        RedVerifications = 1, Passed = 39 };

    private static readonly SteeringOutcomeFacts Complete = new(Rule, EvidenceReadable: true, DeploymentEvidenced: true,
        DeploymentOverdue: false, WindowElapsed: true, CoveredThroughWindowEnd: true, GraceElapsed: false, Baseline, Trial);

    [Fact]
    public void Comparable_windows_retain_an_improvement_and_revert_each_measured_regression()
    {
        var improved = SteeringOutcomePolicy.Decide(Complete);
        Assert.Equal((SteeringOutcomeVerdict.Retain, SteeringOutcomeReasons.Improved, true),
            (improved.Verdict, improved.Reason, improved.Improved));
        var neutral = SteeringOutcomePolicy.Decide(Complete with { Trial = Baseline });
        Assert.Equal((SteeringOutcomeVerdict.Retain, SteeringOutcomeReasons.WithinTolerance), (neutral.Verdict, neutral.Reason));

        foreach (var (trial, metric) in new (SteeringArm, string)[]
                 {
                     (Baseline with { Failures = 7 }, "failure-rate"), // 17.5% against 10% plus 5 points
                     (Baseline with { Timeouts = 4, Hangs = 1 }, "timeout-rate"),
                     (Baseline with { RedVerifications = 7 }, "red-verification-rate"),
                     (Baseline with { P95DurationMs = 370_000 }, "p95-duration"),
                     (Baseline with { P95AdmissionMs = 20_000 }, "p95-admission-wait"),
                     (Baseline with { P95PeakRssBytes = 12L << 30 }, "p95-peak-rss"),
                     (Baseline with { Passed = 26 }, "throughput"),
                 })
        {
            var decision = SteeringOutcomePolicy.Decide(Complete with { Trial = trial });
            Assert.Equal((SteeringOutcomeVerdict.Revert, SteeringOutcomeReasons.MeasuredRegression), (decision.Verdict, decision.Reason));
            Assert.Contains(metric, decision.Regressions);
        }

        // The tolerances are predeclared: changes inside them retain the change.
        var inside = Baseline with { Failures = 6, P95DurationMs = 360_000, P95AdmissionMs = 17_000, P95PeakRssBytes = 11L << 30, Passed = 28 };
        Assert.Equal(SteeringOutcomeVerdict.Retain, SteeringOutcomePolicy.Decide(Complete with { Trial = inside }).Verdict);
    }

    [Fact]
    public void Missing_stale_low_coverage_and_incomparable_evidence_stays_inconclusive()
    {
        Assert.Equal((SteeringOutcomeVerdict.Wait, SteeringOutcomeReasons.DeploymentPending),
            Verdict(Complete with { DeploymentEvidenced = false }));
        Assert.Equal((SteeringOutcomeVerdict.Inconclusive, SteeringOutcomeReasons.DeploymentUnproven),
            Verdict(Complete with { DeploymentEvidenced = false, DeploymentOverdue = true }));
        Assert.Equal((SteeringOutcomeVerdict.Wait, SteeringOutcomeReasons.EvidenceMissing),
            Verdict(Complete with { EvidenceReadable = false }));
        Assert.Equal((SteeringOutcomeVerdict.Inconclusive, SteeringOutcomeReasons.EvidenceMissing),
            Verdict(Complete with { EvidenceReadable = false, GraceElapsed = true }));
        Assert.Equal((SteeringOutcomeVerdict.Wait, SteeringOutcomeReasons.EvidencePending),
            Verdict(Complete with { CoveredThroughWindowEnd = false }));
        Assert.Equal((SteeringOutcomeVerdict.Inconclusive, SteeringOutcomeReasons.EvidenceStale),
            Verdict(Complete with { CoveredThroughWindowEnd = false, GraceElapsed = true }));
        Assert.Equal((SteeringOutcomeVerdict.Wait, SteeringOutcomeReasons.WindowOpen), Verdict(Complete with { WindowElapsed = false }));

        Assert.Equal((SteeringOutcomeVerdict.Inconclusive, SteeringOutcomeReasons.SampleTooSmall),
            Verdict(Complete with { Trial = Trial with { Eligible = 29, Passed = 28, RssMeasured = 29 } }));
        Assert.Equal((SteeringOutcomeVerdict.Inconclusive, SteeringOutcomeReasons.SampleTooSmall),
            Verdict(Complete with { Baseline = Baseline with { Eligible = 29, Passed = 25, RssMeasured = 29 } }));
        Assert.Equal((SteeringOutcomeVerdict.Inconclusive, SteeringOutcomeReasons.CoverageTooLow),
            Verdict(Complete with { Trial = Trial with { Unattributed = 5 } }));
        Assert.Equal((SteeringOutcomeVerdict.Inconclusive, SteeringOutcomeReasons.CoverageTooLow),
            Verdict(Complete with { Baseline = Baseline with { RssMeasured = 35 } }));
        Assert.Equal((SteeringOutcomeVerdict.Inconclusive, SteeringOutcomeReasons.CohortIncomparable),
            Verdict(Complete with { Trial = Trial with { ExcludedHosts = 5 } }));

        // Even a regressed trial cannot be reverted on a sample the rule cannot carry.
        Assert.Equal(SteeringOutcomeVerdict.Inconclusive,
            SteeringOutcomePolicy.Decide(Complete with { Trial = Trial with { Eligible = 20, Passed = 19, RssMeasured = 20, P95DurationMs = 900_000 } }).Verdict);
    }

    [Fact]
    public void An_attributable_safety_or_verification_regression_stops_the_trial_before_the_window_ends()
    {
        var open = Complete with { WindowElapsed = false, Trial = SteeringArm.Empty(1) with { Eligible = 2, Passed = 1, RssMeasured = 2 } };
        Assert.Equal((SteeringOutcomeVerdict.Stop, SteeringOutcomeReasons.NewUnsafeResourceEvent),
            Verdict(open with { Baseline = Baseline with { OomKills = 0 }, Trial = open.Trial with { OomKills = 1, Failures = 1 } }));
        Assert.Equal((SteeringOutcomeVerdict.Stop, SteeringOutcomeReasons.NewUnsafeResourceEvent),
            Verdict(open with { Baseline = Baseline with { Hangs = 0 }, Trial = open.Trial with { Hangs = 1, Failures = 1 } }));
        Assert.Equal((SteeringOutcomeVerdict.Stop, SteeringOutcomeReasons.NewVerificationFailure),
            Verdict(open with { Trial = open.Trial with { StageReds = 1, Failures = 1 } }));
        // (10% + 5 points) of 30 attempts is 4.5: the fifth failure breaches the stop criterion at once.
        Assert.Equal((SteeringOutcomeVerdict.Stop, SteeringOutcomeReasons.StopCriterionBreached),
            Verdict(open with { Trial = open.Trial with { Eligible = 6, Failures = 5, OomKills = 5 } }));
        Assert.Equal(SteeringOutcomeVerdict.Wait,
            SteeringOutcomePolicy.Decide(open with { Trial = open.Trial with { Eligible = 6, Failures = 4, OomKills = 4 } }).Verdict);
        // A kind the baseline already had is not new, and nothing stops before deployment is proven.
        Assert.Equal(SteeringOutcomeVerdict.Wait, SteeringOutcomePolicy.Decide(open with { Trial = open.Trial with { OomKills = 1, Failures = 1 } }).Verdict);
        Assert.Equal(SteeringOutcomeVerdict.Wait, SteeringOutcomePolicy.Decide(open with
        {
            DeploymentEvidenced = false, Baseline = Baseline with { OomKills = 0 }, Trial = open.Trial with { OomKills = 1 },
        }).Verdict);
        Assert.Contains(SteeringOutcomePolicy.StopRules(Rule), rule => rule.Contains("30 attempts", StringComparison.Ordinal));
    }

    [Fact]
    public void One_revert_card_per_experiment_that_closes_only_on_a_verified_restored_revision()
    {
        var fresh = new SteeringRevertFacts(Admitted: true, RevertTargetKnown: true, HistoryReadable: true,
            InterveningEdit: false, RedTip: false, RevertCardState: null, RevertDelivered: false, Restored: false,
            RestoredVerified: false);
        Assert.Equal(new SteeringRevertDecision(SteeringRevertAction.Request, SteeringRevertReasons.RevertRequested),
            SteeringRevertPolicy.Decide(fresh));
        Assert.Equal(SteeringRevertReasons.InterveningEdit, SteeringRevertPolicy.Decide(fresh with { InterveningEdit = true }).Reason);
        Assert.Equal(SteeringRevertReasons.RedTipRecoveryOwns, SteeringRevertPolicy.Decide(fresh with { RedTip = true }).Reason);
        Assert.Equal(SteeringRevertReasons.HistoryUnavailable, SteeringRevertPolicy.Decide(fresh with { HistoryReadable = false }).Reason);
        Assert.Equal(SteeringRevertReasons.RevertTargetUnknown, SteeringRevertPolicy.Decide(fresh with { RevertTargetKnown = false }).Reason);
        Assert.Equal(SteeringRevertReasons.NotAdmitted, SteeringRevertPolicy.Decide(fresh with { Admitted = false }).Reason);
        Assert.Equal(new SteeringRevertDecision(SteeringRevertAction.Close, SteeringRevertReasons.RestoredElsewhere),
            SteeringRevertPolicy.Decide(fresh with { InterveningEdit = true, Restored = true, RestoredVerified = true }));

        // A repeated request with a card in flight changes nothing.
        foreach (var lane in new[] { TaskStates.Ready, TaskStates.Progress, TaskStates.HumanReview })
            Assert.Equal(SteeringRevertAction.Coalesce, SteeringRevertPolicy.Decide(fresh with { RevertCardState = lane }).Action);
        var completed = fresh with { RevertCardState = TaskStates.Completed };
        Assert.Equal(SteeringRevertReasons.RevertNotIntegrated, SteeringRevertPolicy.Decide(completed).Reason);
        Assert.Equal(SteeringRevertReasons.RestoredDeclarationMismatch,
            SteeringRevertPolicy.Decide(completed with { RevertDelivered = true, RestoredVerified = true }).Reason);
        Assert.Equal(SteeringRevertReasons.RestoredVerificationPending,
            SteeringRevertPolicy.Decide(completed with { RevertDelivered = true, Restored = true }).Reason);
        Assert.Equal(new SteeringRevertDecision(SteeringRevertAction.Close, SteeringRevertReasons.RestoredVerified),
            SteeringRevertPolicy.Decide(completed with { RevertDelivered = true, Restored = true, RestoredVerified = true }));
        Assert.Equal(SteeringRevertReasons.RevertCardClosed,
            SteeringRevertPolicy.Decide(fresh with { RevertCardState = TaskStates.Archive }).Reason);
    }

    private static (SteeringOutcomeVerdict, string) Verdict(SteeringOutcomeFacts facts)
    {
        var decision = SteeringOutcomePolicy.Decide(facts);
        return (decision.Verdict, decision.Reason);
    }
}
