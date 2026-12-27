using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Security;
using AgentStudio.StudioData;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsTeamChangeTests : TeamMemberEndpointsTests
{
    [Theory]
    [InlineData("act", "accept", "accept", TaskStates.Completed, null)]
    [InlineData("act", "reject", "reject", TaskStates.Ready, null)]
    [InlineData("act", "accept", "reject", TaskStates.HumanReview, null)]
    [InlineData(null, "accept", "accept", TaskStates.HumanReview, null)]
    [InlineData("shadow", "reject", "reject", TaskStates.HumanReview, null)]
    [InlineData("act", "accept", "accept", TaskStates.HumanReview, "owner-kept")]
    [InlineData("act", "accept", "accept", TaskStates.HumanReview, "failed-gate")]
    [InlineData("act", "accept", "accept", TaskStates.HumanReview, "unintegrated")]
    public async Task Held_acceptance_runs_the_blind_team_flow_and_applies_only_agreement_in_act(
        string? mode, string first, string second, string expectedState, string? guard)
    {
        var model = new AcceptanceAnswers(first, second);
        using var factory = BuildFactory(configureServices: services =>
        {
            TestHostFactory.RemoveBackgroundHostedServices(services);
            services.RemoveAll<CliOneShotRegistry>();
            services.AddSingleton(new CliOneShotRegistry([model]));
        });
        using var owner = await OwnerClientAsync(factory);
        var services = factory.Services;
        var project = RegisterAlpha(factory);
        var scope = new TeamScope(project.WorkspaceId, project.Id);
        var collection = $"/api/workspaces/{scope.WorkspaceId}/team-members/instances";
        var holder = await CreateNoteTeamMember(owner, collection, new("design-lead", new(TeamMemberPlaces.Project, project.Id)));
        var giver = await CreateNoteTeamMember(owner, collection, new("quality-lead", new(TeamMemberPlaces.Project, project.Id)));
        // Ordinary team members become active after their probation.
        _clock.Advance(TimeSpan.FromDays(30));
        var team = new TeamDefinition(1, [holder.InstanceId!, giver.InstanceId!],
            [new(TeamRelation.SecondOpinionFor, giver.InstanceId!, holder.InstanceId!)],
            [new(OperatorOperationIds.CardAcceptance, TeamDecisionRight.WithSecondOpinion, holder.Handle!, scope, mode,
                guard == "owner-kept" ? ["planning"] : null)]);
        services.GetRequiredService<StudioDataRepository>().Write(null,
            new Dictionary<string, string?> { [scope.Path] = JsonSerializer.Serialize(team, TeamDefinition.Json) },
            StudioDataAuthor.Studio, "Publish test acceptance rights");

        var folder = Path.Combine(project.StorageLocation, TaskStates.HumanReview, "acceptance-card");
        Directory.CreateDirectory(Path.Combine(folder, "results"));
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new
        {
            id = "acceptance-card", key = "ALP-456", title = "Held acceptance", state = TaskStates.HumanReview,
            order = 1, agent = "codex", mode = guard == "unintegrated" ? "coding" : "planning", noBranchExpected = guard != "unintegrated",
            enteredLaneAt = expectedState == TaskStates.Completed ? (DateTime?)null : DateTime.UnixEpoch,
        }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "Deliver a plan for the next release.");
        File.WriteAllText(Path.Combine(folder, "results", "status.md"), "The release plan was delivered.");
        if (guard == "failed-gate")
        {
            var pipeline = services.GetRequiredService<PipelineExecutionLog>();
            pipeline.Begin(folder, PipelineCatalogue.Standard, project.DisplayName, "acceptance-card");
            pipeline.RecordStep(folder, new PipelineStepExecution
            {
                StepId = PipelineCatalogue.BuildTestGateStepId,
                Kind = StepKind.Tool, Status = PipelineStepStatus.Failed,
                Verdict = "fail", StartedAt = _clock.GetUtcNow().UtcDateTime, CompletedAt = _clock.GetUtcNow().UtcDateTime,
            });
        }
        var scanner = services.GetRequiredService<TaskScannerService>();
        scanner.InvalidateCache();
        TaskInfo ReadCard() => scanner.FindJob("acceptance-card", project.StorageLocation)!;
        var records = services.GetRequiredService<StudioDecisionStore>();
        var decisions = services.GetRequiredService<AcceptanceTeamDecisions>();
        var rail = services.GetRequiredService<AcceptanceRailHostedService>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await rail.RunOnceAsync(deadline.Token);
        Assert.Equal(expectedState, ReadCard().State);
        if (guard is not null)
        {
            Assert.Empty(records.List("card", "ALP-456"));
            Assert.Empty(model.Prompts);
            return;
        }
        var record = Assert.Single(records.List("card", "ALP-456"));
        var verdicts = record.Timeline.Where(step => step.TeamDecision?.Role is
            TeamDecisionCoordinator.First or TeamDecisionCoordinator.SecondOpinion).ToArray();
        Assert.Equal(2, verdicts.Length);
        Assert.Contains(verdicts, step => step.Choice == first && step.Reasons == AcceptanceAnswers.FirstReason);
        Assert.Contains(verdicts, step => step.Choice == second && step.Reasons == AcceptanceAnswers.SecondReason);
        Assert.Equal(first == second ? "agree" : "split",
            Assert.Single(record.Timeline, step => step.TeamDecision?.Role == TeamDecisionCoordinator.Comparison).TeamDecision!.Comparison);
        Assert.Equal(2, model.Prompts.Count);
        Assert.All(model.Prompts, prompt =>
        {
            Assert.Contains("Deliver a plan for the next release.", prompt);
            Assert.DoesNotContain(AcceptanceAnswers.FirstReason, prompt);
            Assert.DoesNotContain(AcceptanceAnswers.SecondReason, prompt);
        });
        await rail.RunOnceAsync(deadline.Token);
        Assert.Equal(2, model.Prompts.Count);
        Assert.Single(records.List("card", "ALP-456"));

        if (expectedState == TaskStates.Completed)
        {
            Assert.Equal("team-member:" + holder.InstanceId, ReadCard().CompletionClaim!.Actor);
            Assert.Equal("accept", records.Read(record.Id)!.Choice);
        }
        else if (expectedState == TaskStates.Ready)
        {
            var pending = ReadCard().PendingIntent!;
            Assert.Contains(AcceptanceAnswers.FirstReason, pending.Prompt);
            Assert.Contains(AcceptanceAnswers.SecondReason, pending.Prompt);
            Assert.Equal("team-member:" + holder.InstanceId, pending.Author);
            Assert.Equal(record.Id, pending.IntentId);
            Assert.Equal("reject", records.Read(record.Id)!.Choice);
        }
        else
        {
            Assert.Equal(StudioDecisionStatuses.Open, record.Status);
            Assert.Null(ReadCard().PendingIntent);
            Assert.Null(ReadCard().CompletionClaim);
            if (mode == "act")
            {
                var final = Assert.Single(record.Timeline, step => step.TeamDecision?.Role == TeamDecisionCoordinator.Outcome);
                Assert.Null(final.Choice);
                Assert.Contains("owner", final.Reasons);
                WriteAcceptanceEvidence("split.json", record);
            }
            else
            {
                var move = await services.GetRequiredService<TaskTransitionService>().MoveAsync(
                    ReadCard().Id, TaskStates.Completed, project.StorageLocation, deadline.Token,
                    cause: "human:owner", reason: "The owner reviewed the release plan.", operatorOverride: true);
                Assert.Equal(MoveJobStatus.Success, move.Status);
                decisions.ReconcilePending();
                var compared = records.Read(record.Id)!;
                Assert.Equal("accept", compared.Choice);
                Assert.Contains(compared.Timeline, step => step.Kind == "acceptance-human-outcome"
                    && step.Reasons!.Contains(first == "accept" ? "agrees" : "differs"));
                if (mode is null) WriteAcceptanceEvidence("shadow-comparison.json", compared);
            }
        }
        Assert.Contains(services.GetRequiredService<TimelineLog>().ReadAll(ReadCard().FolderPath),
            row => row.Details?.GetValueOrDefault("action") == "team-verdicts"
                && row.Summary.Contains(AcceptanceAnswers.FirstReason) && row.Summary.Contains(AcceptanceAnswers.SecondReason));
    }
}

public abstract partial class TeamMemberEndpointsTests
{
    private protected static void WriteAcceptanceEvidence(string name, StudioDecisionRecord record)
    {
        if (Environment.GetEnvironmentVariable("JOB_RESULTS_DIR") is { } results && Directory.Exists(results))
            File.WriteAllText(Path.Combine(results, name), JsonSerializer.Serialize(record,
                new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
    }

    private protected sealed class AcceptanceAnswers(string first, string second) : ICliOneShot
    {
        internal const string FirstReason = "The first reviewer evaluated the release plan.";
        internal const string SecondReason = "The second reviewer checked the acceptance gap.";
        public string CliType => "claude";
        public ConcurrentBag<string> Prompts { get; } = [];
        private readonly TaskCompletionSource _both = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<CliOneShotResult> RunAsync(CliOneShotRequest request, CancellationToken ct = default)
        {
            Prompts.Add(request.Prompt);
            if (Prompts.Count >= 2) _both.TrySetResult();
            await _both.Task.WaitAsync(ct);
            var isFirst = request.Prompt.StartsWith("You are deciding held-card acceptance as Design lead.", StringComparison.Ordinal);
            var answer = JsonSerializer.Serialize(new
            {
                outcome = isFirst ? first : second,
                reason = isFirst ? FirstReason : SecondReason,
                sensitivity = "not-sensitive",
            });
            return new(true, 0, answer, "", TimeSpan.Zero, answer, null, null, new(null, null), null);
        }
    }
}
