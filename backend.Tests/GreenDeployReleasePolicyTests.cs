using AgentStudio.Deploy;
using AgentStudio.Gates;
using AgentStudio.Integration;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Review;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5469: the release rule itself, the checks it accepts as full, and what identifies a delivery.</summary>
public sealed class GreenDeployReleasePolicyTests : IDisposable
{
    private static readonly string Commit = new('c', 40);
    private static readonly string Delivery = new('d', 40);
    private static readonly DateTimeOffset At = new(2026, 12, 27, 8, 0, 0, TimeSpan.Zero);
    private readonly string _folder = Directory.CreateTempSubdirectory("green-deploy-policy-").FullName;

    [Fact]
    public void A_live_delivery_with_a_green_check_is_released_and_the_reason_names_both()
    {
        var decision = Decide(Facts(new FullCheckFact("nightly post-merge run", FullCheckStatus.Green)));

        Assert.Equal((AiOperatorDisposition.Act, AutonomyClass.A1, AiOperatorEffects.ReleaseFinishedCard),
            (decision.Disposition, decision.Autonomy, decision.Effect));
        Assert.Equal("Delivery dddddddddd runs in production commit cccccccccc with a green nightly post-merge run.", decision.Detail);
    }

    [Theory]
    [InlineData(FullCheckStatus.Red, "check-red")]
    [InlineData(FullCheckStatus.Unreadable, "check-unreadable")]
    [InlineData(FullCheckStatus.Unfinished, null)]
    public void A_red_or_unreadable_check_outweighs_a_green_one_but_a_running_one_does_not(FullCheckStatus other, string? held)
    {
        var decision = Decide(Facts(new("batch gate", FullCheckStatus.Green), new("post-merge run", other)));
        Assert.Equal(held ?? GreenDeployReleasePolicy.ReleaseReason, decision.ReasonCode);
        Assert.Equal(held is null, decision.Disposition == AiOperatorDisposition.Act);
    }

    [Fact]
    public void Every_unmet_condition_holds_with_its_own_reason()
    {
        var met = Facts(new FullCheckFact("batch gate", FullCheckStatus.Green));
        var row = met.Production![0];
        GreenDeployReleaseFacts With(ProductionReleaseFacts changed) => met with { Production = [changed] };
        (string Code, GreenDeployReleaseFacts Facts)[] cases =
        [
            ("setting-off", met with { SettingOn = false }),
            ("delivery-missing", met with { Delivery = null }),
            ("release-taken-back", met with { Earlier = EarlierRelease.TakenBack }),
            ("release-already-set", met with { Earlier = EarlierRelease.Released }),
            ("deploy-unreadable", met with { Production = null }),
            ("deploy-missing", met with { Production = [] }),
            ("deploy-unfinished", With(row with { Deploy = ProductionDeployOutcome.Unfinished })),
            ("deploy-failed", With(row with { Deploy = ProductionDeployOutcome.NotSuccessful })),
            ("deploy-superseded", With(row with { Deploy = ProductionDeployOutcome.RunsAnotherCommit })),
            ("delivery-not-live", With(row with { Delivery = DeliveryContainment.NotContained })),
            ("delivery-unreadable", With(row with { Delivery = DeliveryContainment.Unreadable })),
            ("check-missing", With(row with { Checks = [] })),
            ("check-unfinished", Facts(new FullCheckFact("batch gate", FullCheckStatus.Unfinished))),
            // Production is met only when each production environment is.
            ("check-missing", met with { Production = [row, row with { Environment = "US", Checks = [] }] }),
        ];
        foreach (var (code, facts) in cases)
        {
            var decision = Decide(facts);
            Assert.Equal((code, AiOperatorDisposition.Hold), (decision.ReasonCode, decision.Disposition));
            Assert.EndsWith(".", decision.Detail);
        }
    }

    [Fact]
    public void The_facts_keep_their_meaning_in_a_stored_engine_payload()
    {
        var facts = Facts(new FullCheckFact("batch gate", FullCheckStatus.Green));
        var json = System.Text.Json.JsonSerializer.Serialize(Payload(facts), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));

        Assert.Contains("\"status\":\"Green\"", json);
        Assert.Equal(AiOperatorDisposition.Act, AiOperatorDecisionPolicy.Decide(AgentStudio.Runner.AiOperatorDecisionGateway.ReadPayload(json)).Disposition);
    }

    [Theory]
    [InlineData("window", "green", 1, null)]
    [InlineData("window", "green", 0, FullCheckStatus.Green)]
    [InlineData("nightly", "green", 1, FullCheckStatus.Green)]
    [InlineData("window", "red", 1, FullCheckStatus.Red)]
    [InlineData("nightly", "inconclusive", 0, null)]
    public void Only_a_post_merge_run_that_omitted_no_suite_is_a_full_check(string kind, string status, int omitted, FullCheckStatus? expected)
    {
        var run = Run(kind, status, omitted);
        Assert.Equal(expected, FullCheckEvidence.PostMerge(State(run), Commit)?.Status);
        Assert.Null(FullCheckEvidence.PostMerge(State(run with { TipSha = Delivery }), Commit));
    }

    [Fact]
    public void A_later_full_run_replaces_a_red_one_and_an_affected_run_does_not()
    {
        var red = Run("nightly", "red", 0);
        var affected = Run("window", "green", 2) with { StartedAtUtc = At.AddHours(1) };
        var full = Run("nightly", "green", 0) with { StartedAtUtc = At.AddHours(2) };
        Assert.Equal(FullCheckStatus.Red, FullCheckEvidence.PostMerge(State(red, affected), Commit)!.Status);
        Assert.Equal(FullCheckStatus.Green, FullCheckEvidence.PostMerge(State(full, red, affected), Commit)!.Status);
        Assert.Equal(FullCheckStatus.Unfinished,
            FullCheckEvidence.PostMerge(State() with { ActiveRun = Run("nightly", "running", 0) }, Commit)!.Status);
    }

    [Fact]
    public void A_full_window_run_does_not_clear_a_red_nightly_run_whose_nightly_suite_it_never_ran()
    {
        var red = Run("nightly", "red", 0) with { SuiteSelection = new(["backend", "crash-matrix"], [], []) };
        var window = Run("window", "green", 0) with { StartedAtUtc = At.AddHours(1) };
        var nightly = red with { Status = "green", StartedAtUtc = At.AddHours(2) };
        Assert.Equal(FullCheckStatus.Red, FullCheckEvidence.PostMerge(State(red, window), Commit)!.Status);
        var redWindow = window with { Status = "red", StartedAtUtc = At.AddMinutes(30) };
        Assert.Equal(FullCheckStatus.Red, FullCheckEvidence.PostMerge(State(red, redWindow, window), Commit)!.Status);
        Assert.Equal(FullCheckStatus.Green, FullCheckEvidence.PostMerge(State(red, window, nightly), Commit)!.Status);
        Assert.Equal(FullCheckStatus.Green,
            FullCheckEvidence.PostMerge(State(red with { SuiteSelection = window.SuiteSelection }, window), Commit)!.Status);
    }

    [Fact]
    public void The_batch_gate_counts_only_a_final_verdict_of_the_full_suite_on_the_same_commit()
    {
        var pass = new BatchGateBaseVerdict("alpha", Commit, "digest", "pass", null, "", "", At, BatchGateBaseCheckSources.FullSuite);
        Assert.Equal(FullCheckStatus.Green, FullCheckEvidence.BatchGate([pass], Commit)!.Status);
        Assert.Null(FullCheckEvidence.BatchGate([pass with { Provisional = true }], Commit));
        Assert.Null(FullCheckEvidence.BatchGate([pass with { Source = BatchGateBaseCheckSources.VerifiedAncestor, VerifiedSha = Delivery }], Commit));
        Assert.Null(FullCheckEvidence.BatchGate([pass with { BaseSha = Delivery }], Commit));
        Assert.Equal(FullCheckStatus.Red, FullCheckEvidence.BatchGate(
            [pass, pass with { Outcome = "fail", RecordedAtUtc = At.AddHours(1) }], Commit)!.Status);
    }

    [Fact]
    public void A_pre_main_gate_counts_as_a_full_check_of_exactly_the_tested_commit()
    {
        Record(BuildTestGateVerdict.Skipped);
        Assert.Null(FullCheckEvidence.PreMain([_folder], Commit));
        Record(BuildTestGateVerdict.Ok);
        Assert.Equal(FullCheckStatus.Green, FullCheckEvidence.PreMain(["", _folder], Commit)!.Status);
        Assert.Null(FullCheckEvidence.PreMain([_folder], Delivery));
        Record(BuildTestGateVerdict.Fail, BuildTestGateFailureKind.Environment);
        Assert.Null(FullCheckEvidence.PreMain([_folder], Commit));
        Record(BuildTestGateVerdict.Fail, BuildTestGateFailureKind.Code);
        Assert.Equal(FullCheckStatus.Red, FullCheckEvidence.PreMain([_folder], Commit)!.Status);

        void Record(BuildTestGateVerdict verdict, BuildTestGateFailureKind failure = BuildTestGateFailureKind.None)
            => IntegrationGateReceipts.Record(_folder, "pre-main-test-gate",
                new BuildTestGateResult(verdict, 0, 1, "", "fixture", false, false)
                    { ExpectedSha = Commit, TestedSha = Commit, FailureKind = failure });
    }

    [Fact]
    public void The_current_delivery_is_the_review_subject_and_never_a_superseded_or_older_one()
    {
        var merged = new string('e', 40);
        Assert.Null(CurrentDelivery.Read(_folder));
        Verify(Delivery);
        Assert.Equal(new CurrentDelivery(merged, merged), CurrentDelivery.Read(_folder));

        ReviewSubjectStore.Write(_folder, new() { RunAttemptId = "run", AttemptChainId = "chain", ResultSha = Delivery });
        Assert.Equal(new CurrentDelivery(Delivery, merged), CurrentDelivery.Read(_folder));
        Verify(Commit);
        Assert.Equal(new CurrentDelivery(Delivery, null), CurrentDelivery.Read(_folder));

        ReviewSubjectStore.InvalidateForNewAttempt(_folder);
        Assert.Null(CurrentDelivery.Read(_folder));

        void Verify(string covered) => IntegrationVerificationStore.Write(_folder,
            new() { State = IntegrationVerificationStates.Verified, Sha = merged, DeliveryShas = [covered] });
    }

    [Fact]
    public void A_withdrawal_from_before_deliveries_were_recorded_holds_until_the_card_finishes_again()
    {
        using var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        Assert.Null(ReleaseDecision.Last(timeline, _folder));
        Release("false", null);
        Assert.Equal(EarlierRelease.TakenBack, ReleaseDecision.Last(timeline, _folder)!.About(Delivery));
        timeline.Append(_folder, TimelineEventKinds.LaneChanged, "system", "", details: new() { ["to"] = TaskStates.Completed });
        Assert.Equal(EarlierRelease.None, ReleaseDecision.Last(timeline, _folder)!.About(Delivery));

        Release("true", Delivery);
        Assert.Equal(EarlierRelease.Released, ReleaseDecision.Last(timeline, _folder)!.About(Delivery));
        Release("false", Delivery);
        Assert.Equal(EarlierRelease.TakenBack, ReleaseDecision.Last(timeline, _folder)!.About(Delivery.ToUpperInvariant()));
        Assert.Equal(EarlierRelease.None, ReleaseDecision.Last(timeline, _folder)!.About(Commit));

        void Release(string released, string? delivery)
        {
            var details = new Dictionary<string, string> { ["released"] = released };
            if (delivery is not null) details["delivery"] = delivery;
            timeline.Append(_folder, TimelineEventKinds.TaskReleased, "human:owner", "", details: details);
        }
    }

    private static GreenDeployReleaseFacts Facts(params FullCheckFact[] checks) => new(true, Delivery, EarlierRelease.None,
        [new("Production", Commit, ProductionDeployOutcome.Succeeded, DeliveryContainment.Contained, checks)]);

    private static AiOperatorDecisionPayload Payload(GreenDeployReleaseFacts facts)
        => new(AiOperatorDeciders.GreenDeployRelease, "green-deploy-release:card", GreenDeployRelease: facts);

    private static AiOperatorDecision Decide(GreenDeployReleaseFacts facts) => AiOperatorDecisionPolicy.Decide(Payload(facts));

    private static PostMergeRunRecord Run(string kind, string status, int omitted) => new($"{kind}-{status}", "alpha", kind, Commit,
        null, null, null, 1, [], [], status, At, At.AddMinutes(5))
        { SuiteSelection = new(["backend"], Enumerable.Range(0, omitted).Select(index => "suite-" + index).ToArray(), []) };

    private static PostMergeProjectState State(params PostMergeRunRecord[] runs) => new("alpha", "green", null, null, null, runs);

    public void Dispose() => Directory.Delete(_folder, recursive: true);
}
