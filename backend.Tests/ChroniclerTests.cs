using System.Diagnostics;
using AgentStudio.Cli;
using AgentStudio.DecisionRecords;
using AgentStudio.Deploy;
using AgentStudio.Git;
using AgentStudio.Goals;
using AgentStudio.Milestones;
using AgentStudio.Pipeline;
using AgentStudio.Prompts;
using AgentStudio.Registry;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TeamMembers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

// AGT-5025: the Chronicler's triggers, its milestone proposal with a fake model reply and the
// team lead's confirmation through the team decision coordinator.
public sealed class ChroniclerTests : IDisposable
{
    private const string ChroniclerId = "prs_chronicler";
    private const string LeadId = "prs_lead";
    private const string StoryReply = """
        ```json
        {"name": "Progress view ships", "category": "ui",
         "story": "The owner now sees milestones in the Progress view. The team lead decided the layout. It cost 1,000 tokens."}
        ```
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "chronicler-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.Zero));

    private string Workspace => Path.Combine(_root, "workspace");
    private string Watch => Path.Combine(Workspace, "projects", "demo");
    private string Repo => Path.Combine(_root, "repo");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void The_role_catalogue_lists_the_Chronicler_with_its_three_triggers()
    {
        var descriptor = new TeamMemberCatalogue().Find(ChroniclerRole.Id)!.Descriptor;

        Assert.Equal(("Chronicler", TeamMemberKinds.TeamMember), (descriptor.Title, descriptor.Kind));
        Assert.Equal(["release.published", "concept.approved", "goal.reached"], descriptor.Triggers);
        Assert.Equal([TeamMemberPlaces.Project], descriptor.Places);
        Assert.Empty(TeamMemberDescriptorValidator.Validate(descriptor));
        // The Chronicler may ask for a decision but cannot accept its own proposal alone.
        var grantable = TeamMemberAutonomy.Grantable(descriptor, TeamMemberAutonomy.Propose);
        Assert.Contains(ChroniclerRole.Operation, grantable);
        Assert.DoesNotContain(ChroniclerRole.DecisionKind, grantable);
    }

    [Fact]
    public void Release_trigger_reads_every_release_of_the_project_with_its_commit()
    {
        var at = _clock.GetUtcNow().UtcDateTime;
        var releases = new DeployStore(Config());
        releases.AppendRelease("demo", new ReleaseRecord(new Release("rel-1", "demo", "2026.12.1", new string('c', 40), [],
            "p1", "v1", ["AGT-1"], at, "stable"), []));

        var trigger = Assert.Single(new ChroniclerReleaseTriggers(releases).Read(Placement()));

        Assert.Equal(new ChroniclerTrigger(ChroniclerRole.ReleasePublished, MilestoneSourceKinds.Release, "2026.12.1",
            new string('c', 40), at, "Release 2026.12.1"), trigger);
    }

    [Fact]
    public void Concept_trigger_reads_the_approved_sight_review_of_a_concept_card()
    {
        var approvedAt = _clock.GetUtcNow().UtcDateTime;
        var approved = CardFolder("AGT-20", TaskStates.Completed, TaskModes.Concept, "Progress concept");
        var pending = CardFolder("AGT-21", TaskStates.HumanReview, TaskModes.Concept, "Pending concept");
        var coding = CardFolder("AGT-22", TaskStates.Completed, TaskModes.Coding, "Coding card");
        var pipeline = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        foreach (var (folder, verdict) in new[] { (approved, "sight-review-approved"), (pending, "pending"), (coding, "sight-review-approved") })
        {
            pipeline.Begin(folder, PipelineCatalogue.ForMode(TaskModes.Concept), "demo", Path.GetFileName(folder), approvedAt.AddMinutes(-5));
            pipeline.RecordStep(folder, new PipelineStepExecution
            {
                StepId = PipelineCatalogue.ConceptSightReviewGateStepId, Kind = StepKind.Orchestrator,
                Status = PipelineStepStatus.Passed, StartedAt = approvedAt, CompletedAt = approvedAt, Verdict = verdict,
            });
        }

        var trigger = Assert.Single(new ChroniclerConceptTriggers(Scanner(Config()), pipeline).Read(Placement()));

        Assert.Equal((ChroniclerRole.ConceptApproved, MilestoneSourceKinds.Concept, "AGT-20", "HEAD", approvedAt),
            (trigger.Type, trigger.SourceKind, trigger.SourceRef, trigger.Commit, trigger.At));
        Assert.Equal("Concept AGT-20: Progress concept", trigger.Title);
    }

    [Fact]
    public void Goal_trigger_is_the_move_to_achieved_in_the_goal_history()
    {
        var goal = new GoalView
        {
            Key = "G-3", Title = "Owner reads progress", State = "closed",
            History =
            [
                new("2026-12-01T08:00:00Z", "Operator", "Start.", "proposed", "active"),
                new("2026-12-10T08:00:00Z", "Operator", "Rank.", null, "achieved") { Field = "rank" },
                new("2026-12-12T08:30:00Z", "prs_lead", "Reached.", "active", "achieved"),
                new("2026-12-13T08:00:00Z", "Operator", "Done.", "achieved", "closed"),
            ],
        };

        var trigger = ChroniclerGoalTriggers.Reached(goal)!;

        Assert.Equal(new ChroniclerTrigger(ChroniclerRole.GoalReached, MilestoneSourceKinds.Goal, "G-3", "HEAD",
            new DateTime(2026, 12, 12, 8, 30, 0, DateTimeKind.Utc), "Goal G-3: Owner reads progress"), trigger);
        Assert.Equal(DateTimeKind.Utc, trigger.At.Kind);
        Assert.Null(ChroniclerGoalTriggers.Reached(goal with { History = [goal.History[0]] }));
    }

    [Fact]
    public void Story_reply_is_read_strictly_and_cut_to_150_words()
    {
        var story = ChroniclerText.ParseStory(StoryReply)!;
        Assert.Equal(("Progress view ships", MilestoneCategories.Ui), (story.Name, story.Category));

        var sentences = string.Join(" ", Enumerable.Range(1, 40).Select(n => $"Sentence {n} has five words."));
        var cut = ChroniclerText.ParseStory($$"""{"story": "{{sentences}}", "category": "music"}""")!;
        Assert.Equal(150, ChroniclerText.Words(cut.Text));
        Assert.EndsWith("Sentence 30 has five words.", cut.Text);
        Assert.Null(cut.Category);
        var words = string.Join(" ", Enumerable.Repeat("word", 200));
        Assert.Equal(150, ChroniclerText.Words(ChroniclerText.ParseStory($$"""{"story": "{{words}}"}""")!.Text));

        Assert.Null(ChroniclerText.ParseStory("The story without JSON."));
        Assert.Null(ChroniclerText.ParseStory("""{"name": "No story"}"""));
        Assert.Null(ChroniclerText.ParseVerdict("""{"verdict": "ship", "reason": "Yes."}"""));
        Assert.Equal(new ChroniclerVerdict("reject", "Not a step.", "not-sensitive", null),
            ChroniclerText.ParseVerdict("""{"verdict": "reject", "reason": "Not a step."}"""));
    }

    // MachineBound: a fixture repository compared through the real git service.
    [Theory, Trait("Category", "MachineBound")]
    [InlineData(ChroniclerRole.ReleasePublished)]
    [InlineData(ChroniclerRole.ConceptApproved)]
    [InlineData(ChroniclerRole.GoalReached)]
    public async Task A_trigger_produces_one_proposal_that_the_team_lead_confirms_through_the_coordinator(string type)
    {
        var (first, _) = FixtureRepository();
        var activatedAt = _clock.GetUtcNow().UtcDateTime.AddDays(-1);
        CompletedCard("AGT-30", activatedAt.AddHours(1), "progress-view-light.png");
        var trigger = Trigger(type, first, activatedAt.AddHours(2));
        var old = trigger with { SourceRef = trigger.SourceRef + "-old", At = activatedAt.AddHours(-1) };
        var model = new Model(StoryReply, """{"verdict": "confirm", "reason": "The view is real and the story is true.", "sensitivity": "not-sensitive"}""");
        var (chronicler, service, decisions, store) = Build(model, [trigger, old], UpwardPlan);

        await chronicler.SweepAsync(CancellationToken.None);

        // One proposal for the trigger; the event before the activation is left alone.
        var milestone = Assert.Single(service.List("demo", null, "human:owner").List!.Milestones);
        Assert.Equal((trigger.SourceKind, trigger.SourceRef, ChroniclerId), (milestone.SourceKind, milestone.SourceRef, milestone.ProposedBy));
        Assert.Equal(("Progress view ships", MilestoneCategories.Ui), (milestone.Name, milestone.Category));
        Assert.True(ChroniclerText.Words(milestone.Story!) <= ChroniclerRole.StoryWords);
        Assert.StartsWith("The owner now sees milestones", milestone.Story);
        Assert.Equal(type == ChroniclerRole.ReleasePublished ? first : Git("rev-parse", "HEAD"), milestone.Commit);
        // The milestone API computed the comparison; the Chronicler read it before it wrote the story.
        Assert.Equal(MilestoneCodeChangeStates.FirstMilestone, milestone.CodeChange.State);
        Assert.Equal(["progress-view"], milestone.UiChange.Views.Select(view => view.View));
        Assert.Contains("\"viewsChanged\": 1", model.Prompts[0]);
        Assert.Contains(trigger.SourceRef, model.Prompts[0]);

        // The team lead confirmed it through the coordinator, on the milestone's own decision record.
        Assert.Equal(MilestoneStates.Confirmed, milestone.State);
        Assert.Equal((LeadId, MilestoneDeciderKinds.TeamMember), (milestone.DecidedBy, milestone.DecidedByKind));
        Assert.Equal("The view is real and the story is true.", milestone.Pitch);
        var record = decisions.Read(milestone.DecisionRecordKey!)!;
        Assert.Equal(("confirm", StudioDecisionStatuses.Decided), (record.Choice, record.Status));
        Assert.Equal(["milestone-proposed", "team-start", "team-proposal", "team-upward", "team-outcome", "milestone-confirm"],
            record.Timeline.Select(step => step.Kind));
        Assert.Equal([ChroniclerId, LeadId], record.Places.TeamMemberIds);
        Assert.Contains(new MilestoneDecisionLink(record.Id, "confirm", LeadId, MilestoneDeciderKinds.TeamMember,
            MilestoneDecisionRelations.Decision), milestone.Decisions);
        Assert.Equal(record.Id, model.DecisionIds[1]);

        // A second sweep proposes nothing again and asks no model.
        await chronicler.SweepAsync(CancellationToken.None);
        Assert.Single(store.List("demo"));
        Assert.Equal(2, model.Prompts.Count);
    }

    [Fact, Trait("Category", "MachineBound")]
    public async Task Without_a_team_file_the_owner_decides_on_the_record_the_Chronicler_opened()
    {
        var (first, _) = FixtureRepository();
        var model = new Model(StoryReply, "unused");
        var (chronicler, service, decisions, _) = Build(model,
            [Trigger(ChroniclerRole.ReleasePublished, first, _clock.GetUtcNow().UtcDateTime)], plan: null);

        await chronicler.SweepAsync(CancellationToken.None);
        await chronicler.SweepAsync(CancellationToken.None);

        var proposed = Assert.Single(service.List("demo", null, "human:owner").List!.Milestones);
        Assert.Equal(MilestoneStates.Proposed, proposed.State);
        Assert.Single(model.Prompts);
        var key = Assert.Single(decisions.List("team-member", ChroniclerId)).Id;
        Assert.Equal(StudioDecisionStatuses.Open, decisions.Read(key)!.Status);

        var confirmed = service.Confirm(new DefaultHttpContext(), "demo", proposed.Id, new("Ships as told.", "human:owner"));

        Assert.Null(confirmed.Error);
        Assert.Equal((key, MilestoneDeciderKinds.Owner), (confirmed.Milestone!.DecisionRecordKey, confirmed.Milestone.DecidedByKind));
        var record = decisions.Read(key)!;
        Assert.Equal(("confirm", "milestone-confirm"), (record.Choice, record.Timeline[^1].Kind));
        Assert.Contains(record.Timeline, step => step.TeamDecision?.Role == TeamDecisionCoordinator.Outcome && step.Choice is null);
    }

    [Fact, Trait("Category", "MachineBound")]
    public async Task A_rejected_milestone_is_not_proposed_again_and_a_failing_model_is_left_after_three_attempts()
    {
        var (first, second) = FixtureRepository();
        var now = _clock.GetUtcNow().UtcDateTime;
        var model = new Model(StoryReply, """{"verdict": "reject", "reason": "Nothing changed for the user.", "sensitivity": "not-sensitive"}""");
        var (chronicler, service, _, store) = Build(model,
            [Trigger(ChroniclerRole.ReleasePublished, first, now)], UpwardPlan);

        await chronicler.SweepAsync(CancellationToken.None);
        await chronicler.SweepAsync(CancellationToken.None);

        var rejected = Assert.Single(store.List("demo"));
        Assert.Equal((MilestoneStates.Rejected, LeadId), (rejected.State, rejected.DecidedBy));
        Assert.Equal(2, model.Prompts.Count);

        var failing = new Model("no json here", "unused");
        var (again, _, _, _) = Build(failing, [Trigger(ChroniclerRole.GoalReached, second, now)], UpwardPlan);
        for (var sweep = 0; sweep < Chronicler.AttemptsPerTrigger + 2; sweep++)
            await again.SweepAsync(CancellationToken.None);
        Assert.Equal(Chronicler.AttemptsPerTrigger, failing.Prompts.Count);
        Assert.Single(store.List("demo"));
        Assert.Single(service.List("demo", null, "human:owner").List!.Milestones);
    }

    private static (StudioTeamDecisionPlan, string?) UpwardPlan(TeamDecisionRequest request) =>
        (new(request.MemberId, TeamDecisionRight.UpwardOnly, null, null, LeadId, [LeadId, TeamDecisionRight.Owner],
            request.Outcomes), "team-1");

    private static ChroniclerTrigger Trigger(string type, string commit, DateTime at) => type switch
    {
        ChroniclerRole.ReleasePublished => new(type, MilestoneSourceKinds.Release, "2026.12.1", commit, at, "Release 2026.12.1"),
        ChroniclerRole.ConceptApproved => new(type, MilestoneSourceKinds.Concept, "AGT-20", "HEAD", at, "Concept AGT-20: Progress"),
        _ => new(type, MilestoneSourceKinds.Goal, "G-3", "HEAD", at, "Goal G-3: Owner reads progress"),
    };

    private (Chronicler Chronicler, MilestoneService Service, StudioDecisionStore Decisions, MilestoneStore Store) Build(
        Model model, IReadOnlyList<ChroniclerTrigger> triggers,
        Func<TeamDecisionRequest, (StudioTeamDecisionPlan, string?)>? plan)
    {
        var config = Config();
        var scanner = Scanner(config);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        var decisions = new StudioDecisionStore(config, new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance));
        var store = new MilestoneStore(config);
        var service = new MilestoneService(store, decisions, git, scanner,
            new ScreenshotIndexService(scanner, NullLogger<ScreenshotIndexService>.Instance), new NoUsage(), _clock,
            NullLogger<MilestoneService>.Instance);
        var team = new Team(Placement(), Activation("chief-of-staff", LeadId, _clock.GetUtcNow().UtcDateTime.AddDays(-30)));
        var prompts = new RuntimePromptService(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PromptTemplates:OverridePath"] = Path.Combine(_root, "prompt-overrides"),
        }).Build(), NullLogger<RuntimePromptService>.Instance);
        var chronicler = new Chronicler(team, [new Source(triggers)], service, store, decisions,
            new TeamDecisionCoordinator(decisions, null!, _clock), new CliOneShotRegistry([model]), prompts, _clock,
            NullLogger<Chronicler>.Instance)
        {
            // Without a plan the team reserves the decision for the owner, as without a team file.
            ReadPlan = plan ?? (request => (new(request.MemberId, TeamDecisionRight.OwnerOnly, null, null, null,
                [TeamDecisionRight.Owner], request.Outcomes), null)),
            CallTimeout = TimeSpan.FromSeconds(30),
        };
        return (chronicler, service, decisions, store);
    }

    private ChroniclerPlacement Placement() => new("workspace", "demo", "demo", Watch,
        Activation(ChroniclerRole.Id, ChroniclerId, _clock.GetUtcNow().UtcDateTime.AddDays(-1)));

    private static TeamMemberActivationV1 Activation(string role, string instance, DateTime at)
    {
        var descriptor = new TeamMemberCatalogue().Find(role)!.Descriptor;
        return new TeamMemberActivationV1(instance, TeamMemberSources.Catalogue, TeamMemberStates.Active, 1,
            descriptor.Revision, TeamMemberDescriptorDigest.Compute(descriptor), descriptor, new(null, null, null),
            descriptor.Attributes, descriptor.Budget, descriptor.Scope, descriptor.Operations, at, "owner", at, null, null, [])
        {
            InstanceId = instance, RoleId = role, Place = new(TeamMemberPlaces.Project, "demo"),
        };
    }

    private IConfiguration Config() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["TaskRepository"] = Workspace,
        ["WatchPaths:0:Name"] = "demo", ["WatchPaths:0:Path"] = Watch,
        ["WatchPaths:0:RootPath"] = Repo, ["WatchPaths:0:RepositoryPath"] = Repo,
    }).Build();

    private static TaskScannerService Scanner(IConfiguration config) => new(config, NullLogger<TaskScannerService>.Instance,
        new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));

    private string CardFolder(string key, string lane, string mode, string title)
    {
        foreach (var each in TaskStates.All) Directory.CreateDirectory(Path.Combine(Watch, each));
        var folder = Path.Combine(Watch, lane, key.ToLowerInvariant());
        Directory.CreateDirectory(folder);
        var at = _clock.GetUtcNow().UtcDateTime;
        File.WriteAllText(Path.Combine(folder, "task.json"), System.Text.Json.JsonSerializer.Serialize(new
        { id = key.ToLowerInvariant(), key, title, state = lane, mode, order = 1, agent = "codex", createdAt = at, enteredLaneAt = at }));
        return folder;
    }

    private void CompletedCard(string key, DateTime at, string screenshot)
    {
        var folder = CardFolder(key, TaskStates.Completed, TaskModes.Coding, "Card " + key);
        var results = Directory.CreateDirectory(Path.Combine(folder, "results")).FullName;
        var path = Path.Combine(results, screenshot);
        File.WriteAllBytes(path, [0x89, 0x50, 0x4E, 0x47]);
        File.SetLastWriteTimeUtc(path, at);
    }

    private (string First, string Second) FixtureRepository()
    {
        Directory.CreateDirectory(Repo);
        Git("init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(Repo, "README.md"), "readme\n");
        Git("add", "-A");
        Git("commit", "-q", "-m", "first");
        var first = Git("rev-parse", "HEAD");
        File.WriteAllText(Path.Combine(Repo, "README.md"), "readme\nmore\n");
        Git("add", "-A");
        Git("commit", "-q", "-m", "second");
        return (first, Git("rev-parse", "HEAD"));
    }

    private string Git(params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = Repo, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
        };
        foreach (var argument in new[] { "-c", "user.name=Fixture", "-c", "user.email=fixture@example.com",
                     "-c", "commit.gpgsign=false" }.Concat(arguments))
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)} failed: {error}");
        return output.Trim();
    }

    private sealed class Team(ChroniclerPlacement placement, TeamMemberActivationV1 lead) : IChroniclerTeam
    {
        public IReadOnlyList<ChroniclerPlacement> Placements() => [placement];

        public TeamMemberActivationV1? ActiveMember(string workspaceId, string memberId) =>
            memberId == lead.InstanceId ? lead : null;
    }

    private sealed class Source(IReadOnlyList<ChroniclerTrigger> triggers) : IChroniclerTriggerSource
    {
        public IEnumerable<ChroniclerTrigger> Read(ChroniclerPlacement placement) => triggers;
    }

    private sealed class NoUsage : IMilestoneCardUsage
    {
        public TaskTokenSummary? Read(string project, string watchPath, string cardId) => null;
    }

    /// <summary>Answers the story prompt with <paramref name="story"/> and the decision prompt with <paramref name="verdict"/>.</summary>
    private sealed class Model(string story, string verdict) : ICliOneShot
    {
        public string CliType => CliTypes.Claude;
        public List<string> Prompts { get; } = [];
        public List<string?> DecisionIds { get; } = [];

        public Task<CliOneShotResult> RunAsync(CliOneShotRequest request, CancellationToken ct = default)
        {
            lock (Prompts)
            {
                Prompts.Add(request.Prompt);
                DecisionIds.Add(AgentStudio.Tokens.ModelInvocationPublisher.Current?.DecisionId);
            }
            var reply = request.TemplateRef == ChroniclerRole.StoryTemplate ? story : verdict;
            return Task.FromResult(new CliOneShotResult(true, 0, reply, "", TimeSpan.Zero, reply,
                new OrchestratorTokenUsage { Model = request.Model, InputTokens = 40, OutputTokens = 20 }, null,
                new(null, null), null));
        }
    }
}
