using AgentStudio.DecisionRecords;
using System.Diagnostics;
using CodexCliRelease = AgentStudio.TaskServer.Contracts.CodexCliRelease;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace AgentStudio.Tests;

public partial class ReviewDecisionOrchestratorTests
{
    [Fact]
    public async Task ResearchDone_WithPrimaryHtml_ReviewsOnlyRequirementFit_AndCompletesOnPass()
    {
        const string slug = "research-report";
        SeedReviewJobWithDone(slug, mode: TaskModes.Research);
        var folder = Path.Combine(_watchPath, TaskStates.AutoReview, slug);
        CompletionContentEvidence.StampLocalRun(folder);
        var results = Path.Combine(folder, "results");
        Directory.CreateDirectory(results);
        File.WriteAllText(
            Path.Combine(results, "report.html"),
            "<!doctype html><html lang=\"en\"><title>Research report</title><body>Ready.</body></html>");
        var aspectCalls = new List<string>();
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TaskRepository"] = _workspace }).Build();
        var records = new StudioDecisionStore(config, new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance));
        var orchestrator = BuildOrchestratorWithAspects(aspect =>
        {
            aspectCalls.Add(aspect);
            return "[[ASPECT_VERDICT: status=pass; summary=The report answers the brief; "
                + "evidence_checked=results/report.html; missing=none]]\n[[TASK_DONE]]";
        }, decisionRecords: records);

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        var moved = Path.Combine(_watchPath, TaskStates.HumanReview, slug);
        Assert.True(Directory.Exists(moved));
        Assert.Equal(["requirement-fit"], aspectCalls);
        Assert.Equal(["aspect-requirement-fit.md"],
            Directory.EnumerateFiles(moved, "aspect-*.md").Select(Path.GetFileName));
        var record = ReadOnlyDecisionRecord();
        Assert.Equal(ReviewDecisionKind.AcceptAsDone, record.Kind);
        var shared = Assert.Single(records.List("card", slug));
        Assert.Equal(shared.Id, record.DecisionId);
        Assert.Equal(record.Reason, shared.Reasons);
        Assert.Contains("results/report.html", record.Reason);
        Assert.Contains("Requirement fit of the report: pass", record.Reason);

        // AGT-3565: the pass is the content verdict completion reads.
        var card = new TaskInfo { Id = slug, Mode = TaskModes.Research, FolderPath = moved };
        var decision = CompletionContentPolicy.Decide(CompletionContentEvidence.Read(card, null));
        Assert.True(decision.Accepted, decision.Message);
    }

    [Fact]
    public async Task ResearchDone_RequirementFitConcerns_StillHandsOff_ButCompletionRefuses()
    {
        const string slug = "research-concerns";
        SeedReviewJobWithDone(slug, mode: TaskModes.Research);
        var folder = Path.Combine(_watchPath, TaskStates.AutoReview, slug);
        CompletionContentEvidence.StampLocalRun(folder);
        Directory.CreateDirectory(Path.Combine(folder, "results"));
        File.WriteAllText(Path.Combine(folder, "results", "report.html"),
            "<html><body>Half of the research.</body></html>");
        var orchestrator = BuildOrchestratorWithAspects(_ =>
            "[[ASPECT_VERDICT: status=concerns; summary=One question is open; "
            + "evidence_checked=results/report.html; missing=the second question]]\n[[TASK_DONE]]");

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        var moved = Path.Combine(_watchPath, TaskStates.HumanReview, slug);
        Assert.True(Directory.Exists(moved));
        var card = new TaskInfo { Id = slug, Mode = TaskModes.Research, FolderPath = moved };
        var decision = CompletionContentPolicy.Decide(CompletionContentEvidence.Read(card, null));
        Assert.False(decision.Accepted);
        Assert.Contains("requirement-fit verdict was concerns", decision.Message);
    }

    [Theory]
    [InlineData(true, true, TaskStates.HumanReview)]
    [InlineData(false, true, TaskStates.HumanReview)]
    [InlineData(false, false, TaskStates.Escalated)]
    public async Task ResearchDone_FailedSummary_ReviewsTheReportOrEscalates(
        bool hasAgentStatus, bool hasReport, string expectedLane)
    {
        const string slug = "research-failed-summary";
        SeedReviewJobWithDone(slug, mode: TaskModes.Research);
        var folder = Path.Combine(_watchPath, TaskStates.AutoReview, slug);
        Directory.CreateDirectory(Path.Combine(folder, "results"));
        if (hasReport)
            File.WriteAllText(Path.Combine(folder, "results", "report.html"),
                "<html><body>Agent research result</body></html>");
        if (hasAgentStatus)
            File.WriteAllText(Path.Combine(folder, "results", "status.md"),
                "# Agent status\n\nResearch is complete.\n");
        var pipelineLog = new PipelineExecutionLog(
            TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        pipelineLog.Begin(folder, PipelineCatalogue.ForMode(TaskModes.Research), Project, slug);
        pipelineLog.RecordStep(folder, new PipelineStepExecution
        {
            StepId = PipelineCatalogue.SummaryAssessmentStepId,
            Kind = StepKind.Orchestrator,
            Status = PipelineStepStatus.Failed,
            Reason = "one-shot exited with code 1",
            CompletedAt = DateTime.UnixEpoch,
        });
        var aspectCalls = new List<string>();
        var orchestrator = BuildOrchestratorWithAspects(
            aspect =>
            {
                aspectCalls.Add(aspect);
                return "[[ASPECT_VERDICT: status=pass; summary=The report answers the brief; "
                    + "evidence_checked=results/report.html; missing=none]]\n[[TASK_DONE]]";
            },
            pipelineLog: pipelineLog);

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        var moved = Path.Combine(_watchPath, expectedLane, slug);
        Assert.True(Directory.Exists(moved));
        if (hasAgentStatus)
            Assert.Contains("Research is complete", File.ReadAllText(Path.Combine(moved, "status.md")));
        var record = ReadOnlyDecisionRecord();
        Assert.Equal(hasReport ? ReviewDecisionKind.AcceptAsDone : ReviewDecisionKind.Escalate,
            record.Kind);
        Assert.Contains(_timeline.ReadAll(moved), evt =>
            evt.Kind == (hasReport ? TimelineEventKinds.ResultSummaryPending
                : TimelineEventKinds.OrchestratorEscalated));
        // AGT-3565: the report review runs after a failed summary step too.
        Assert.Equal(hasReport ? ["requirement-fit"] : [], aspectCalls);
        var steps = pipelineLog.Read(moved)!.Steps;
        Assert.Equal(PipelineStepStatus.Failed,
            steps.Single(step => step.StepId == PipelineCatalogue.SummaryAssessmentStepId).Status);
        if (hasReport)
            Assert.Equal(PipelineStepStatus.Passed,
                steps.Single(step => step.StepId == PipelineCatalogue.RequirementFitStepId).Status);
        Assert.Equal(hasReport ? PipelineStepStatus.Passed : PipelineStepStatus.Failed,
            steps.Single(step => step.StepId == PipelineCatalogue.OrchestratorDecisionStepId).Status);
    }

    [Fact]
    public async Task ResearchDone_WithInvalidPrimaryHtml_ReissuesWithoutRunningAspects()
    {
        const string slug = "research-invalid-report";
        SeedReviewJobWithDone(slug, mode: TaskModes.Research);
        var results = Path.Combine(_watchPath, TaskStates.AutoReview, slug, "results");
        Directory.CreateDirectory(results);
        File.WriteAllText(Path.Combine(results, "report.html"), "not an HTML document");
        var aspectCalls = 0;
        var orchestrator = BuildOrchestratorWithAspects(_ =>
        {
            aspectCalls++;
            return "[[ASPECT_VERDICT: status=pass; summary=should not run]]\n[[TASK_DONE]]";
        });

        await orchestrator.TickOnceAsync(_workspace, CancellationToken.None);

        var moved = Path.Combine(_watchPath, TaskStates.Ready, slug);
        Assert.True(Directory.Exists(moved));
        Assert.Equal(0, aspectCalls);
        var record = ReadOnlyDecisionRecord();
        Assert.Equal(ReviewDecisionKind.Reissue, record.Kind);
        Assert.Contains("valid HTML document", record.Reason);
    }
}
