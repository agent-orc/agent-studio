using AgentStudio.CliHosting.RuntimeAssets;
using AgentStudio.Integration;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5411: which recorded push steps hold a publication, without files or a clock.</summary>
public sealed class RuntimePublicationBlockerFactsTests
{
    private const string Unavailable = RuntimeAssetPublicationPolicy.EvidenceUnavailable;
    private const string Changed = RuntimeAssetPublicationPolicy.EvidenceChanged;
    private const string Waiting = RuntimeAssetPublicationPolicy.CatalogWaiting;
    private static readonly DateTime Since = DateTime.UnixEpoch.AddDays(1);
    private static readonly string Sha = new('a', 40);
    private static readonly string OtherSha = new('b', 40);

    [Theory]
    [InlineData(PipelineStepStatus.Failed, Unavailable, true)]
    [InlineData(PipelineStepStatus.Failed, Changed, true)]
    [InlineData(PipelineStepStatus.Failed, RuntimeAssetPublicationResult.IncompatibleStatus, true)]
    [InlineData(PipelineStepStatus.Failed, "push-rejected", false)]
    [InlineData(PipelineStepStatus.Failed, null, false)]
    [InlineData(PipelineStepStatus.Passed, Unavailable, false)]
    public void FailedPush_HoldsThePublication_OnlyForARuntimeVerdict(
        PipelineStepStatus status, string? verdict, bool held)
    {
        var record = Record(Push(verdict) with { Status = status });

        Assert.False(MergeIntoDevelopRunner.NamesRuntimeCatalogWait(record));
        Assert.Equal(held ? new RuntimePublicationBlockerFacts(Since, verdict!, null, Since.AddMinutes(1)) : null,
            MergeIntoDevelopRunner.ReadRuntimePublicationBlockerFacts(record, null));
    }

    [Fact]
    public void NoPush_AnUnstartedPush_OrALaterMerge_HoldsNothing()
    {
        Assert.Null(Facts(Record()));
        Assert.Null(Facts(Record(Push(Unavailable) with { StartedAt = null })));
        Assert.Null(Facts(Record(Merge(Since.AddMinutes(2)), Push(Unavailable))));
        Assert.NotNull(Facts(Record(Merge(Since), Push(Unavailable))));
    }

    [Fact]
    public void CatalogWait_HoldsOnlyTheReviewedResult()
    {
        var record = Record(Push(Waiting) with { Status = PipelineStepStatus.Pending, ReviewedResultSha = Sha });

        Assert.True(MergeIntoDevelopRunner.NamesRuntimeCatalogWait(record));
        Assert.Equal(Unavailable, Facts(record, Sha)?.Status);
        Assert.Null(Facts(record, OtherSha));
        Assert.Null(Facts(record));
    }

    [Theory]
    [InlineData(Changed, null, Changed)]
    [InlineData(null, "Waiting for the runtime catalog (" + Changed + "). Readers moved.", Changed)]
    [InlineData(null, "Waiting for the runtime catalog (" + Unavailable + "). Readers moved.", Unavailable)]
    public void CatalogWait_TakesItsStatusFromTheStepOrItsReason(string? recorded, string? reason, string expected)
    {
        var facts = Facts(Record(Push(Waiting) with
        {
            Status = PipelineStepStatus.Pending, ReviewedResultSha = Sha,
            RuntimeCompatibilityStatus = recorded, Reason = reason,
        }), Sha);

        Assert.Equal(expected, facts?.Status);
        Assert.Equal(reason is null ? null : "Readers moved.", facts?.Line);
    }

    [Fact]
    public void Status_ShowsTheFirstDetailLine_AndAnAgeThatIsNeverNegative()
    {
        var facts = Facts(Record(Push(Unavailable) with
        {
            VerdictSummary = $"Publication failed ({Unavailable}); \n  First line.\nSecond line.",
        }))!;
        Assert.Equal("First line.", facts.Line);

        var status = MergeIntoDevelopRunner.BuildRuntimePublicationBlocker(facts, TaskStates.Completed, Since.AddSeconds(90));
        Assert.Equal(90, status.ParkedForSeconds);
        Assert.Equal($"{Unavailable}: First line.", status.Reason);
        Assert.Equal(TaskStates.Completed, status.Lane);

        var bare = MergeIntoDevelopRunner.BuildRuntimePublicationBlocker(
            facts with { Line = null }, TaskStates.Completed, Since.AddSeconds(-5));
        Assert.Equal(0, bare.ParkedForSeconds);
        Assert.Equal(Unavailable, bare.Reason);
        Assert.Equal("Runtime compatibility verification held publication.", bare.Detail);
    }

    private static RuntimePublicationBlockerFacts? Facts(PipelineExecutionRecord record, string? sha = null)
        => MergeIntoDevelopRunner.ReadRuntimePublicationBlockerFacts(record, sha);

    private static PipelineStepExecution Push(string? verdict) => new()
    {
        StepId = PipelineCatalogue.MergeIntoDevelopPushStepId, Kind = StepKind.Tool,
        Status = PipelineStepStatus.Failed, Verdict = verdict, StartedAt = Since, CompletedAt = Since.AddMinutes(1),
    };

    private static PipelineStepExecution Merge(DateTime startedAt) => new()
    {
        StepId = PipelineCatalogue.MergeIntoDevelopStepId, Kind = StepKind.Tool,
        Status = PipelineStepStatus.Passed, StartedAt = startedAt, CompletedAt = startedAt,
    };

    private static PipelineExecutionRecord Record(params PipelineStepExecution[] steps) => new()
    {
        PipelineId = "standard", PipelineVersion = PipelineCatalogue.Standard.Version,
        Project = "fixture", JobId = "card", StartedAt = Since, Steps = [.. steps],
    };
}
