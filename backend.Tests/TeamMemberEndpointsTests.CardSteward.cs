using System.Net;
using System.Net.Http.Json;
using AgentStudio.TeamMembers;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;
using CreateTaskRequest = AgentStudio.Shared.CreateTaskRequest;

namespace AgentStudio.Tests;

public sealed partial class TeamMemberEndpointsSteeringTests : TeamMemberEndpointsTests
{
    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData("active")]
    [InlineData("shadow")]
    [InlineData("model-error")]
    [InlineData("transport-error")]
    [InlineData("late")]
    [InlineData("pass")]
    public async Task Card_steward_checks_Ready_and_only_a_timely_active_objection_holds(string scenario)
    {
        var model = new StewardModel(scenario);
        await using var factory = BuildFactory(configureServices: services =>
        {
            TestHostFactory.RemoveBackgroundHostedServices(services);
            services.RemoveAll<CliOneShotRegistry>();
            services.AddSingleton(new CliOneShotRegistry([model]));
            services.AddSingleton(sp => new BriefCheckEntry(
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                    { [BriefCheckEntry.EnabledKey] = "true" }).Build(),
                sp.GetRequiredService<ProjectSettingsService>(), sp.GetRequiredService<ILogger<BriefCheckEntry>>(),
                sp.GetRequiredService<TimelineLog>(), clock: _clock));
        });
        using var owner = await OwnerClientAsync(factory);
        var services = factory.Services;
        var project = SetNotesRepository(services.GetRequiredService<ProjectRegistry>(), RegisterAlpha(factory));
        var teamMembers = $"/api/workspaces/{project.WorkspaceId}/team-members";
        var shadow = await CreateNoteTeamMember(owner, teamMembers + "/instances",
            new(CardStewardRole.Id, new(TeamMemberPlaces.Project, project.Id)));
        Assert.Equal(TeamMemberStates.Shadow, shadow.State);
        var instance = $"{teamMembers}/instances/{shadow.InstanceId}";
        var now = _clock.GetUtcNow().UtcDateTime;
        WriteGitNotes(project, shadow,
        [
            new("N-12", "owner-preference", "owner", DateOnly.FromDateTime(now), null, [],
                "The owner decided that project decisions belong in project data."),
        ]);
        if (scenario != "shadow")
        {
            await ReadOk(owner.PostAsJsonAsync("/api/auth/step-up", new { code = CurrentCode() }));
            using var activated = await owner.PostAsJsonAsync(instance + "/activate", new { });
            Assert.True(activated.IsSuccessStatusCode, await activated.Content.ReadAsStringAsync());
            Assert.Equal(TeamMemberStates.Active, (await activated.Content.ReadFromJsonAsync<TeamMemberActivationV1>())!.State);
        }

        services.GetRequiredService<BriefCheckEntry>().SetWorkerRunning(true);
        var id = services.GetRequiredService<TaskMutationService>().CreateJob(new CreateTaskRequest
        {
            Title = "Build the project dependency tests",
            Summary = "Puts the project dependency build rule in RemoteReviewPlanBuilder.",
            PromptMarkdown = "Before the --no-build test run, hard-code a build of DependencyMap.Tests in platform code.",
            TargetState = TaskStates.Preparation,
            WatchPath = project.StorageLocation,
            Agent = "codex",
            CliType = "codex",
        })!;
        Assert.Equal(MoveJobStatus.Success, services.GetRequiredService<TaskStateMachine>()
            .MoveJob(id, TaskStates.Ready, project.StorageLocation, cause: TimelineActors.Human("owner")).Status);
        var scanner = services.GetRequiredService<TaskScannerService>();
        TaskInfo ReadCard() => scanner.FindJob(id, project.StorageLocation)!;
        Assert.True(BriefCheckGate.Holds(ReadCard(), now));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var tick = Task.WhenAll(services.GetRequiredService<BriefCheckService>().Tick(deadline.Token));
        var steward = services.GetRequiredService<CardStewardCheck>();
        try
        {
            var prompt = await model.StewardPrompt.Task.WaitAsync(deadline.Token);
            await model.GuideStarted.Task.WaitAsync(deadline.Token);
            Assert.Contains("hard-code a build of DependencyMap.Tests", prompt);
            Assert.Contains("The owner decided that project decisions belong in project data.", prompt);
            Assert.Contains("N-12", prompt);
            if (scenario != "late")
            {
                model.FinishSteward.SetResult();
                await steward.DrainAsync().WaitAsync(deadline.Token);
            }
            model.FinishGuide.SetResult();
            await tick.WaitAsync(deadline.Token);
            var card = ReadCard();
            if (scenario == "late")
            {
                Assert.False(model.FinishSteward.Task.IsCompleted);
                Assert.False(BriefCheckGate.Holds(card, now));
                model.FinishSteward.SetResult();
                await steward.DrainAsync().WaitAsync(deadline.Token);
                card = ReadCard();
            }

            var rows = services.GetRequiredService<TeamMemberItemStore>().List(project.WorkspaceId);
            if (scenario == "active")
            {
                Assert.Equal(TaskStates.Preparation, card.State);
                var objection = Assert.Single(card.BriefCheck!.Findings);
                Assert.Equal("Project decisions belong in project data.", objection.Reason);
                Assert.Equal(["N-12"], objection.Sources);
                Assert.Equal(shadow.InstanceId, objection.TeamMemberInstanceId);
                var route = $"/api/tasks/{card.Key ?? card.Id}/brief-check/disagree?watchPath={Uri.EscapeDataString(project.StorageLocation!)}";
                using var bad = await owner.PostAsJsonAsync(route, new { reason = " " });
                Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
                const string reason = "This is a platform-wide rule. Put the evidence in the next brief.";
                await ReadOk(owner.PostAsJsonAsync(route, new { reason }));
                await ReadOk(owner.PostAsJsonAsync(route, new { reason }));
                Assert.Equal(TaskStates.Ready, ReadCard().State);
                Assert.Equal("disagree", ReadCard().BriefCheck!.ActorAction);
                var notes = (await owner.GetFromJsonAsync<TeamMemberNoteView[]>(instance + "/notes"))!;
                var lesson = Assert.Single(notes, row => row.Note.Kind == "lesson").Note;
                Assert.Equal((card.Key ?? card.Id, reason), (lesson.Source, lesson.Text));
            }
            else
            {
                Assert.Equal(TaskStates.Ready, card.State);
                Assert.Equal(BriefCheckStatuses.Pass, card.BriefCheck!.Status);
                Assert.False(BriefCheckGate.Holds(card, now));
                Assert.Empty(card.BriefCheck.Findings);
                if (scenario == "shadow")
                {
                    var item = Assert.Single(rows);
                    Assert.Equal(shadow.InstanceId, item.InstanceId);
                    Assert.Equal("N-12", Assert.Single(item.Evidence).Ref);
                }
                else Assert.Empty(rows);
            }
            var log = services.GetRequiredService<TeamMemberSchedulingService>()
                .ReadLog(project.WorkspaceId, shadow.InstanceId!, null, 20).Entries;
            Assert.Contains($"note:{project.Id}:N-12", Assert.Single(log, row => row.Event.Kind == "run-start").Event.SourceIds);
            var end = Assert.Single(log, row => row.Event.Kind == "run-end").Event;
            Assert.Equal(scenario is "model-error" or "transport-error" ? "failed" : "completed", end.State);
        }
        finally
        {
            deadline.Cancel();
            await tick;
            await steward.DrainAsync();
        }
    }
}

public abstract partial class TeamMemberEndpointsTests
{
    private protected sealed class StewardModel(string scenario) : ICliOneShot
    {
        public string CliType => "codex";
        public TaskCompletionSource<string> StewardPrompt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource GuideStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FinishGuide { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FinishSteward { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<CliOneShotResult> RunAsync(CliOneShotRequest request, CancellationToken ct = default)
        {
            const string pass = """{"verdict":"pass","findings":[]}""";
            if (request.Source == BriefCheckRunner.StepId)
            {
                GuideStarted.SetResult();
                await FinishGuide.Task.WaitAsync(ct);
                return Reply(pass);
            }
            Assert.Equal(CardStewardRole.Id, request.Source);
            StewardPrompt.SetResult(request.Prompt);
            await FinishSteward.Task.WaitAsync(ct);
            if (scenario == "transport-error") throw new HttpRequestException("Test transport failure.");
            if (scenario == "model-error")
                return new(false, 1, "", "", TimeSpan.Zero, null, null, null, new(null, null), "Test model failure.");
            return Reply(scenario == "pass" ? pass : """
                {"verdict":"findings","findings":[{"reason":"Project decisions belong in project data.",
                 "quote":"hard-code a build of DependencyMap.Tests", "proposal":"Declare the build in project rules.",
                 "sources":["N-12"]}]}
                """);
        }

        private static CliOneShotResult Reply(string answer) =>
            new(true, 0, answer, "", TimeSpan.Zero, answer, null, null, new(null, null), null);
    }
}
