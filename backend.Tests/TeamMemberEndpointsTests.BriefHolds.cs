using System.Net.Http.Json;
using AgentStudio.DecisionRecords;
using AgentStudio.Registry;
using AgentStudio.Tasks;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;
using CreateTaskRequest = AgentStudio.Shared.CreateTaskRequest;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsSteeringTests : TeamMemberEndpointsTests
{
    [Theory]
    [InlineData("AGT", "run-anyway")]
    [InlineData("AGT", "skip")]
    [InlineData("AGT", "edited")]
    [InlineData("ALP", "none")]
    public async Task Card_steward_reviews_only_AGT_holds_and_reports_the_human_outcome(string code, string action)
    {
        var model = new HoldReviewModel(action);
        await using var factory = BuildFactory(configureServices: services =>
        {
            TestHostFactory.RemoveBackgroundHostedServices(services);
            services.RemoveAll<CliOneShotRegistry>();
            services.AddSingleton(new CliOneShotRegistry([model]));
            services.AddSingleton(sp => new BriefCheckEntry(
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                    { [BriefCheckEntry.EnabledKey] = "true" }).Build(),
                sp.GetRequiredService<ProjectSettingsService>(), sp.GetRequiredService<ILogger<BriefCheckEntry>>(),
                sp.GetRequiredService<TimelineLog>(), clock: _clock,
                decisions: sp.GetRequiredService<StudioDecisionStore>()));
        });
        using var owner = await OwnerClientAsync(factory);
        var services = factory.Services;
        var projects = services.GetRequiredService<ProjectRegistry>();
        var project = projects.SetShortCode(RegisterAlpha(factory).Id, code);
        var members = $"/api/workspaces/{project.WorkspaceId}/team-members";
        var activation = await CreateNoteTeamMember(owner, members + "/instances",
            new(CardStewardRole.Id, new(TeamMemberPlaces.Project, project.Id)));
        if (action == "run-anyway")
        {
            await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
            using var activated = await owner.PostAsJsonAsync($"{members}/instances/{activation.InstanceId}/activate", new { });
            Assert.True(activated.IsSuccessStatusCode, await activated.Content.ReadAsStringAsync());
            Assert.Equal(TeamMemberStates.Active, (await activated.Content.ReadFromJsonAsync<TeamMemberActivationV1>())!.State);
        }
        var entry = services.GetRequiredService<BriefCheckEntry>();
        entry.SetWorkerRunning(true);
        var mutations = services.GetRequiredService<TaskMutationService>();
        var states = services.GetRequiredService<TaskStateMachine>();
        var id = mutations.CreateJob(new CreateTaskRequest
        {
            Title = "Check dependency rules",
            Summary = "Places the dependency rule in the project.",
            PromptMarkdown = "Original brief with a missing follow-up.",
            TargetState = TaskStates.Preparation,
            WatchPath = project.StorageLocation,
            Agent = "codex",
            CliType = "codex",
        })!;
        void Promote() => Assert.Equal(MoveJobStatus.Success,
            states.MoveJob(id, TaskStates.Ready, project.StorageLocation, cause: TimelineActors.Human("owner")).Status);
        TaskInfo ReadCard() => services.GetRequiredService<TaskScannerService>().FindJob(id, project.StorageLocation)!;
        var worker = services.GetRequiredService<BriefCheckService>();
        var steward = services.GetRequiredService<CardStewardCheck>();
        var records = services.GetRequiredService<StudioDecisionStore>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        try
        {
            Promote();
            await Task.WhenAll(worker.Tick(deadline.Token));
            var card = ReadCard();
            Assert.Equal(TaskStates.Preparation, card.State);
            var firstId = Assert.IsType<string>(card.BriefCheck!.DecisionId);
            var runs = worker.Tick(deadline.Token);
            if (code != "AGT")
            {
                Assert.Empty(runs);
                await steward.DrainAsync();
                Assert.Equal(0, model.HoldCalls);
                Assert.DoesNotContain(records.Read(firstId)!.Timeline, step => step.BriefHold is not null);
                Assert.Empty(await ReadReportsAsync(owner, members));
                return;
            }

            var run = Assert.Single(runs);
            var prompt = await model.HoldPrompt.Task.WaitAsync(deadline.Token);
            Assert.Contains("Original brief with a missing follow-up.", prompt);
            Assert.Contains("Name the follow-up card.", prompt);
            Assert.Empty(worker.Tick(deadline.Token));
            Assert.Equal(StudioDecisionStatuses.Open, records.Read(firstId)!.Status);

            var route = $"/api/tasks/{card.Key ?? card.Id}/brief-check/{action}?watchPath={Uri.EscapeDataString(project.StorageLocation!)}";
            if (action == "skip")
            {
                // A late Shadow answer must preserve the already effective human result.
                _clock.Advance(TimeSpan.FromSeconds(20));
                await ReadOk(owner.PostAsJsonAsync(route, new { reason = "The check is unnecessary for this card." }));
            }
            else
                _clock.Advance(TimeSpan.FromSeconds(5));

            model.FinishHold.TrySetResult();
            await run.WaitAsync(deadline.Token);
            var shadow = records.Read(firstId)!;
            // AGT-4982: without a published team the steward decides alone in Shadow; its sensitive
            // rating finds no second-opinion giver, and the team outcome carries its verdict.
            var shadowStep = Assert.Single(shadow.Timeline, step => step.TeamDecision?.Role == TeamDecisionCoordinator.First);
            Assert.Equal("No second opinion in the team.", Assert.Single(shadow.Timeline,
                step => step.TeamDecision?.Role == TeamDecisionCoordinator.NoSecondOpinion).Reasons);
            var teamOutcome = Assert.Single(shadow.Timeline, step => step.TeamDecision?.Role == TeamDecisionCoordinator.Outcome);
            Assert.Equal(shadowStep.Choice, teamOutcome.Choice);
            Assert.All(shadow.Timeline.Where(step => step.TeamDecision is not null), step => Assert.True(step.TeamDecision!.Shadow));
            Assert.Empty(records.PendingBriefHolds());
            var decider = Assert.Single(shadowStep.Deciders);
            Assert.Equal((true, activation.InstanceId), (decider.Shadow, decider.Identity));
            Assert.Contains(decider.ReadSources!, source => source.Ref == "finding:1");
            Assert.Equal("decisive", Assert.Single(decider.Citations!).Weight);
            Assert.Equal(("sensitive", "The verdict would bypass a finding."),
                (shadowStep.Sensitivity, shadowStep.SensitivityReason));
            Assert.Equal(TaskStates.Preparation, ReadCard().State);
            Assert.Equal(action == "skip" ? "skipped" : "findings", shadow.Choice);

            if (action == "edited")
            {
                _clock.Advance(TimeSpan.FromSeconds(15));
                Assert.True(mutations.UpdateJobFile(id, "prompt.md",
                    "Revised brief with a missing follow-up.", project.StorageLocation, TimelineActors.Human("owner")));
                Promote();
                Assert.Null(ReadCard().BriefCheck!.DecisionId);
                await Task.WhenAll(worker.Tick(deadline.Token));
                Assert.NotEqual(firstId, ReadCard().BriefCheck!.DecisionId);
                await Task.WhenAll(worker.Tick(deadline.Token));
                Assert.Equal("Name the follow-up card in the brief.", shadowStep.RequiredChange);
            }
            else if (action == "run-anyway")
            {
                _clock.Advance(TimeSpan.FromSeconds(15));
                await ReadOk(owner.PostAsJsonAsync(route, new { reason = "Proceed with the existing brief." }));
                Assert.Equal(firstId, ReadCard().BriefCheck!.DecisionId);
                Assert.Equal(TaskStates.Ready, ReadCard().State);
            }

            var settled = records.Read(firstId)!;
            Assert.Equal(StudioDecisionStatuses.Decided, settled.Status);
            var expectedStep = action == "skip" ? BriefCheckStatuses.Skipped : action;
            var humanStep = Assert.Single(settled.Timeline, step => step.Kind == expectedStep);
            var human = Assert.Single(humanStep.Deciders);
            Assert.False(human.Shadow);
            Assert.True(TimelineActors.IsHuman(human.Identity));
            Assert.Equal(humanStep.Choice, settled.Choice);
            Assert.Equal(firstId, records.List("team-member", activation.InstanceId!).Single(row => row.Id == firstId).Id);
            Assert.Empty(worker.Tick(deadline.Token));
            Assert.Equal(action == "edited" ? 2 : 1, model.HoldCalls);

            var report = Assert.Single(await ReadReportsAsync(owner, members), row => row.Template == CardStewardHoldReport.Template);
            Assert.Equal(activation.InstanceId, report.InstanceId);
            var figures = report.OpenItems.ToDictionary(item => item.ItemId, item => item.Body);
            Assert.Contains(action == "edited" ? "2 holds, 2 Shadow verdicts" : "1 hold, 1 Shadow verdict", figures["holds"]);
            Assert.Contains(action == "skip" ? "0 of 1" : "1 of 1", figures["agreement"]);
            Assert.Contains("Human: 20 s", figures["timing"]);
            Assert.Contains(action == "edited" ? "1 of 2" : "0 of 1", figures["recurrence"]);
        }
        finally
        {
            deadline.Cancel();
            await steward.DrainAsync();
        }
    }
}

public abstract partial class TeamMemberEndpointsTests
{
    private protected sealed class HoldReviewModel(string action) : ICliOneShot
    {
        public string CliType => "codex";
        public TaskCompletionSource<string> HoldPrompt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FinishHold { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _holdCalls;
        public int HoldCalls => Volatile.Read(ref _holdCalls);

        public async Task<CliOneShotResult> RunAsync(CliOneShotRequest request, CancellationToken ct = default)
        {
            string answer;
            if (request.Source == BriefCheckRunner.StepId)
                answer = """
                    {"verdict":"findings","findings":[{"item":"4","quote":"missing follow-up","proposal":"Name the follow-up card."}]}
                    """;
            else if (request.TemplateRef == CardStewardCheck.HoldTemplateName)
            {
                Interlocked.Increment(ref _holdCalls);
                HoldPrompt.TrySetResult(request.Prompt);
                await FinishHold.Task.WaitAsync(ct);
                var verdict = action switch
                {
                    "edited" => "release-after-edit",
                    "skip" => "keep",
                    _ => "release",
                };
                answer = $$"""
                    {"verdict":"{{verdict}}","reason":"The follow-up is the only finding.",
                     "requiredChange":"Name the follow-up card in the brief.",
                     "sensitivity":"sensitive","sensitivityReason":"The verdict would bypass a finding.",
                     "citations":[{"ref":"finding:1","weight":"decisive","quote":"Name the follow-up card."}]}
                    """;
            }
            else
                answer = """{"verdict":"pass","findings":[]}""";
            return new(true, 0, answer, "", TimeSpan.Zero, answer, null, null, new(null, null), null);
        }
    }
}
