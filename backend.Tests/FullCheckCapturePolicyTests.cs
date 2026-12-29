using AgentStudio.Gates;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TestRuns;
using Xunit;

namespace AgentStudio.Tests;

public sealed class FullCheckCapturePolicyTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    private static readonly PostMergeRunRecord Window = new("run", "demo", "window", new string('a', 40),
        null, null, null, 1, ["npm run test:ci"], [new("npm run test:ci", 0, false)],
        "green", Start, Start.AddMinutes(1));

    [Fact]
    public void Only_terminal_full_executions_supply_history()
    {
        Assert.True(FullCheckPolicy.Includes(Window));
        Assert.False(FullCheckPolicy.Includes(Window with { Status = "running" }));
        Assert.False(FullCheckPolicy.Includes(Window with { Status = "skipped" }));
        var partial = Window with { SuiteSelection = new(["frontend"], ["backend"], []) };
        Assert.False(FullCheckPolicy.Includes(partial));
        Assert.True(FullCheckPolicy.Includes(partial with { Kind = "nightly" }));
        var request = new BuildTestGateRequest("repo", Window.TipSha, "batch-gate")
            { GateId = "batch-gate", RequiredTestLevel = TestExecutionLevels.Full };
        var gate = new BuildTestGateResult(BuildTestGateVerdict.Ok, 0, 1, "", "", false, false);
        Assert.True(FullCheckPolicy.Includes(request, gate));
        Assert.False(FullCheckPolicy.Includes(request, gate with { VerdictSource = GateVerdictSource.CacheHit }));
        Assert.False(FullCheckPolicy.Includes(request with { GateId = "review" }, gate));
    }

    [Fact]
    public void Attachments_require_a_terminal_command_and_a_suite()
    {
        Assert.True(FullCheckPolicy.ValidReports(Window));
        var reports = new Dictionary<string, FullCheckReport> { [Window.Commands[0]] = new("frontend", [1]) };
        var run = Window with { Reports = reports };
        Assert.True(FullCheckPolicy.ValidReports(run));
        Assert.False(FullCheckPolicy.ValidReports(run with { Status = "running" }));
        reports[Window.Commands[0]] = new("", null);
        Assert.False(FullCheckPolicy.ValidReports(run));
        reports[Window.Commands[0]] = null!;
        Assert.False(FullCheckPolicy.ValidReports(run));
    }

    [Fact]
    public void Promotion_metadata_is_validated_independently_of_report_bytes()
    {
        var end = Start.AddMinutes(1);
        var stage = new PromotionStageRequest("test", 5, "frontend", [1, 2]);
        var check = new PromotionCheckRequest("release_1", Start, true, [stage]);
        Assert.True(FullCheckPolicy.ValidPromotion(null, end));
        Assert.True(FullCheckPolicy.ValidPromotion(check, end));
        Assert.False(FullCheckPolicy.ValidPromotion(check with { RunId = "bad/id" }, end));
        Assert.False(FullCheckPolicy.ValidPromotion(check with { StartedAtUtc = end.AddSeconds(1) }, end));
        Assert.False(FullCheckPolicy.ValidPromotion(check with { Stages = null! }, end));
        Assert.False(FullCheckPolicy.ValidPromotion(check with { Stages = [stage with { Suite = null }] }, end));
        Assert.False(FullCheckPolicy.ValidPromotion(check with { Stages = [stage with { DurationMs = -1 }] }, end));
    }

    [Fact]
    public void A_missing_shard_keeps_the_first_failure_and_partial_counts()
    {
        var capture = FullCheckPolicy.PostMerge(Window, null);
        var failure = new FullCheckCase("form", "save", "failed", 6, "first");
        var (summary, cases) = FullCheckPolicy.Summarize(capture.Check,
            [new("frontend", [failure]), new("frontend", [failure with { Outcome = "passed" }]), new("frontend", null)]);
        Assert.Equal(failure, Assert.Single(cases).Value);
        Assert.Equal(1, summary.RedCount);
        Assert.Equal("no result", Assert.Single(summary.Suites).Status);
    }
}
