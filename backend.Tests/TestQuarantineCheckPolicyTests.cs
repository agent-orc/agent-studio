using AgentStudio.OrchestrationDecisions;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5683: which held quarantines a requested develop check serves.</summary>
public sealed class TestQuarantineCheckPolicyTests
{
    private static readonly RedTestLiftRun Pass = new(RedTestResult.Pass, true, true);
    private static readonly RedTestLiftRun Fail = Pass with { Result = RedTestResult.Fail };
    private static readonly RedTestLiftRun Unknown = Pass with { Result = RedTestResult.Unknown };
    private static readonly RedTestLiftRun BeforeRepair = Fail with { ContainsRepairIntegration = false };
    private static readonly DevelopCheckFacts Idle = new(false, false, false, false, true, 0, EvidenceCurrent: true);

    public static TheoryData<RedTestLiftRun[], int?, bool> Evidence => new()
    {
        { [], 1, true },
        { [BeforeRepair], 1, true },
        { [BeforeRepair, Pass], 2, true },
        { [Fail, Pass], 2, true },
        { [Pass, Pass], null, false },
        { [Pass, Unknown], 1, true },
        { [Pass, Pass with { StandardEnvelope = false }], 1, true },
        { [Pass, Fail with { StandardEnvelope = false }], 1, true },
        { [Pass, Fail], 1, false },
    };

    [Theory]
    [MemberData(nameof(Evidence))]
    public void The_covering_runs_decide_which_check_is_awaited_and_whether_a_run_can_help(RedTestLiftRun[] runs,
        int? awaited, bool requested)
    {
        Assert.Equal(awaited, TestQuarantineCheckPolicy.AwaitedCheck(runs));
        Assert.Equal(requested, TestQuarantineCheckPolicy.Request(Idle, [new("q", "T", runs, true)]).Count == 1);
        Assert.Empty(TestQuarantineCheckPolicy.Request(Idle, [new("q", "T", runs, false)]));
    }

    public static TheoryData<DevelopCheckFacts> Blocked =>
    [
        Idle with { RunActive = true }, Idle with { WindowPending = true }, Idle with { CheckQueued = true },
        Idle with { DevelopStopped = true }, Idle with { UsesPostMergeRuns = false },
        Idle with { EvidenceCurrent = false },
        Idle with { RequestsForTip = TestQuarantineCheckPolicy.MaximumRequestsPerTip },
    ];

    [Theory]
    [MemberData(nameof(Blocked))]
    public void Nothing_is_requested_while_the_line_is_busy_stopped_or_out_of_requests(DevelopCheckFacts develop)
    {
        HeldQuarantineCheckFacts held = new("q", "T", [Pass], true);
        Assert.Empty(TestQuarantineCheckPolicy.Request(develop, [held]));
        Assert.Single(TestQuarantineCheckPolicy.Request(Idle with { RequestsForTip = 1 }, [held]));
    }

    [Theory]
    [InlineData(1, false, false, true, "Awaits the first of two green develop checks; the repair is not in the newest develop tip.")]
    [InlineData(1, true, false, false, "Awaits the first of two green develop checks; it is not requested.")]
    [InlineData(2, true, false, true, "Awaits the second of two green develop checks; it is requested.")]
    [InlineData(2, true, true, true, "Awaits the second of two green develop checks; it is running.")]
    [InlineData(null, true, false, false, "Both green develop checks passed; the hold ends at its next evaluation.")]
    public void The_waiting_text_names_the_check_and_its_state(int? awaited, bool repairInTip, bool running, bool requested, string expected)
        => Assert.Equal(expected, TestQuarantineCheckPolicy.Describe(awaited, repairInTip, running, requested));

    [Fact]
    public void A_queued_check_must_measure_a_repaired_tip_and_serve_the_named_hold()
    {
        var at = DateTimeOffset.UnixEpoch;
        var state = PostMergeProjectState.Empty("demo");
        PostMergeQuarantineCheck check = new("q", 2, ["fixed"]);
        Assert.True(TestQuarantineCheckPolicy.Requested(state with { PendingWindow = new("fixed", at, at, 30, null) }, check));
        Assert.False(TestQuarantineCheckPolicy.Requested(state with { PendingWindow = new("fixed", null, at, 30, null) }, check));
        Assert.True(TestQuarantineCheckPolicy.Requested(state with { NightlyRequiredTipSha = "fixed" }, check));
        Assert.False(TestQuarantineCheckPolicy.Requested(state with { GateSubjectId = "other" }, check));

        var fresh = state with
        {
            FreshRun = new("fixed", at, "Studio", "check"),
            QuarantineCheckRequests = [new("fixed", at, "check", ["q", "other"])],
        };
        Assert.False(TestQuarantineCheckPolicy.Requested(fresh with { NightlyRequiredTipSha = "older" }, check));
        Assert.False(TestQuarantineCheckPolicy.Requested(fresh with { PendingWindow = new("older", at, at, 30, null) }, check));
        Assert.True(TestQuarantineCheckPolicy.Requested(fresh with { PendingWindow = new("fixed", null, at, 30, null) }, check));
        Assert.True(TestQuarantineCheckPolicy.Requested(fresh, check));
        Assert.False(TestQuarantineCheckPolicy.Requested(fresh, check with { QuarantineId = "unrelated" }));
        Assert.False(TestQuarantineCheckPolicy.Requested(fresh, check with { RepairTips = ["newer"] }));
        Assert.True(TestQuarantineCheckPolicy.Requested(fresh with { FreshRun = new("fixed", at.AddMinutes(1), "owner", "again") }, check));
    }

    [Fact]
    public void Only_the_matching_fresh_request_can_add_a_nightly_suite_to_a_window()
    {
        var at = DateTimeOffset.UnixEpoch;
        PostMergeQuarantineCheck check = new("q", 1, ["fixed"]) { NightlySuiteId = "processes" };
        PostMergeQuarantineCheckRequest request = new("fixed", at, "check", ["q"]);
        var state = PostMergeProjectState.Empty("demo") with
        {
            PendingWindow = new("fixed", at, at, 30, null),
            QuarantineCheckRequests = [request],
        };
        Assert.False(TestQuarantineCheckPolicy.Requested(state, check));
        Assert.Null(state.PendingQuarantineRequest());
        state = state with { FreshRun = new("fixed", at, "Studio", "check") };
        Assert.False(TestQuarantineCheckPolicy.Requested(state, check));
        state = state with { QuarantineCheckRequests = [request with { NightlySuiteIds = ["processes"] }] };
        Assert.True(TestQuarantineCheckPolicy.Requested(state, check));
        Assert.False(TestQuarantineCheckPolicy.Requested(state with
            { FreshRun = new("fixed", at.AddSeconds(1), "owner", "again") }, check));
        Assert.True(TestQuarantineCheckPolicy.Requested(state with { NightlyRequiredTipSha = "fixed" }, check));
    }

    [Fact]
    public void A_report_without_an_opening_time_is_no_pending_window()
    {
        var at = DateTimeOffset.UnixEpoch;
        Assert.False(TestQuarantineCheckPolicy.WindowPending(null));
        Assert.False(TestQuarantineCheckPolicy.WindowPending(new("tip", null, at, 30, null)));
        Assert.True(TestQuarantineCheckPolicy.WindowPending(new("tip", at, at, 30, null)));
    }
}
