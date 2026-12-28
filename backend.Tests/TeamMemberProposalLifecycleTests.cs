using AgentStudio.DecisionRecords;
using System.Text.Json;
using AgentStudio.Git;
using AgentStudio.Improvements;
using AgentStudio.TeamMembers;
using AgentStudio.Watcher;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: every decision gets the fixed Now, and the day of the list is only copied.

/// <summary>
/// Team member proposal decisions (team member team PT-6) go through the scout
/// lifecycle: accept promotes through the concept Dossier's promote-concept
/// plan and spawn ledger, reject writes the Watcher fingerprint suppression,
/// defer keeps the proposal decidable, and a closed item answers a conflict.
/// </summary>
public sealed class TeamMemberProposalLifecycleTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 11, 13, 9, 0, 0, DateTimeKind.Utc);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "team-member-lifecycle-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Accept_promotes_through_the_concept_spawn_ledger_and_a_second_decision_conflicts()
    {
        var fixture = Build(TaskStates.HumanReview);
        var item = fixture.Proposal();

        var accepted = fixture.Lifecycle.Decide("main", item.Id, new TeamMemberItemDecision("accepted"), Now);
        var decision = Assert.Single(fixture.Records.List("team-member", accepted.InstanceId!));
        Assert.Equal((accepted.DecisionId, "accepted"), (decision.Id, decision.Choice));
        Assert.Equal(decision.Id, accepted.History[^1].DecisionId);

        Assert.Equal("accepted", accepted.State);
        var card = fixture.Scanner.FindJob(accepted.PromotedTaskKey!, fixture.TaskStore)!;
        Assert.Equal((TaskModes.Coding, TaskStates.Preparation, "Add backup check"), (card.Mode, card.State, card.Title));
        Assert.Equal("docs/delivery-flow/index.html", card.Dossier?.Path);
        Assert.Equal("plan", card.Dossier?.Section);
        Assert.Contains($"item `{item.Id}`", File.ReadAllText(Path.Combine(card.FolderPath, "prompt.md")));
        Assert.Contains(SpawnedTaskLedger.Read(fixture.Source.FolderPath, NullLogger.Instance),
            record => record.Reason == "persona-proposal:" + item.Id && record.TargetJobId == card.Id);
        Assert.Equal("owner-accepted", accepted.History[^1].Reason);

        var conflict = Assert.Throws<TeamMemberDecisionConflictException>(() =>
            fixture.Lifecycle.Decide("main", item.Id, new TeamMemberItemDecision("rejected"), Now));
        Assert.Equal("team-member-item-already-decided", conflict.Code);
    }

    [Fact]
    public void Accepted_design_walk_proposal_passes_the_walk_id_to_the_created_card()
    {
        var walkId = DesignWalkCapture.Id(Now);
        var fixture = Build(TaskStates.HumanReview);
        var item = fixture.Items.Upsert("main", "design-1", "design-lead", "occ-walk",
            Draft() with
            {
                Kind = TeamMemberItemKinds.Proposal,
                DossierKey = fixture.Source.Key ?? fixture.Source.Id,
                DraftCard = true,
                DesignWalk = new(walkId, [walkId + "/taskboard-dark.png"], ["DR-13"]),
            }, 0, Now);
        var accepted = fixture.Lifecycle.Decide("main", item.Id, new("accepted"), Now);
        var card = fixture.Scanner.FindJob(accepted.PromotedTaskKey!, fixture.TaskStore)!;
        Assert.Equal(TaskStates.Preparation, card.State);
        using var task = JsonDocument.Parse(File.ReadAllText(Path.Combine(card.FolderPath, "task.json")));
        Assert.Equal(walkId, task.RootElement.GetProperty("triggeredBy").GetString());
    }

    [Theory]
    [InlineData(29.4)]
    [InlineData(12.0)]
    public void An_accepted_scout_draft_creates_a_card_with_its_improvement(double newest)
    {
        var fixture = Build(TaskStates.HumanReview);
        var item = fixture.Items.Upsert("main", "scout-1", ImprovementScoutRole.Id, "occ-1", Draft() with
        {
            Kind = TeamMemberItemKinds.Proposal, DossierKey = fixture.Source.Key ?? fixture.Source.Id, DraftCard = true,
            Improvement = new("coding.build", 20),
        }, 0, Now);
        // The value can fall below the target while the draft waits; the release still works.
        fixture.Losses.Write(fixture.ProjectId, ImprovementLossList.Empty with
        {
            Day = new DateOnly(2026, 11, 13), Losses = [new("coding.build", "Builds in coding runs", "run", 5, newest, null, null, [])],
        });

        var accepted = fixture.Lifecycle.Decide("main", item.Id, new("accepted"), Now);

        var card = fixture.Scanner.FindJob(accepted.PromotedTaskKey!, fixture.TaskStore)!;
        Assert.Equal(TaskStates.Preparation, card.State);
        Assert.Equal(new TaskImprovement
        {
            LossKey = "coding.build", TargetMinutesPerCard = 20, StartMinutesPerCard = newest, StartDay = new DateOnly(2026, 11, 13),
        }, card.Improvement);
        var plain = fixture.Lifecycle.Decide("main", fixture.Proposal().Id, new("accepted"), Now);
        Assert.Null(fixture.Scanner.FindJob(plain.PromotedTaskKey!, fixture.TaskStore)!.Improvement);
    }

    [Fact]
    public void An_accepted_taken_back_lesson_creates_the_card_that_removes_the_change()
    {
        var fixture = Build(TaskStates.HumanReview);
        var card = fixture.ClosedCheck();
        var item = fixture.LessonProposal(card);

        var accepted = fixture.Lifecycle.Decide("main", item.Id, new("accepted"), Now, "owner-1");

        var removal = fixture.Scanner.FindJob(accepted.PromotedTaskKey!, fixture.TaskStore)!;
        Assert.Equal((TaskStates.Preparation, "Add backup check"), (removal.State, removal.Title));
        var lesson = fixture.Scanner.FindJob(card.Id, fixture.TaskStore)!.Improvement!.Lesson!;
        Assert.Equal(("taken-back", "The value rose.", removal.Key ?? removal.Id, "human:owner-1"),
            (lesson.Decision, lesson.Reason, lesson.FollowUpCard, lesson.Author));
    }

    [Fact]
    public void A_lesson_that_a_person_wrote_first_stays_and_no_card_is_created()
    {
        var fixture = Build(TaskStates.HumanReview);
        var card = fixture.ClosedCheck();
        var item = fixture.LessonProposal(card);
        Assert.Equal(ImprovementLessonStatus.Saved,
            fixture.Lessons.Save(card, new("standard", "It helps.", "Check each backup."), "human:owner", replace: true).Status);

        Assert.Equal("improvement-lesson-exists", Assert.Throws<TeamMemberDecisionConflictException>(() =>
            fixture.Lifecycle.Decide("main", item.Id, new("accepted"), Now)).Code);

        Assert.Equal("standard", fixture.Scanner.FindJob(card.Id, fixture.TaskStore)!.Improvement!.Lesson!.Decision);
        Assert.Equal("draft", fixture.Items.Find("main", item.Id)!.State);
        Assert.Empty(SpawnedTaskLedger.Read(fixture.Source.FolderPath, NullLogger.Instance));
    }

    [Fact]
    public void Promoted_teamMember_proposal_and_concept_slice_carry_the_summary_and_the_guide_sections()
    {
        var fixture = Build(TaskStates.HumanReview);
        var item = fixture.Items.Upsert("main", "warden-1", "operations-warden", "occ-1",
            Draft() with
            {
                Kind = TeamMemberItemKinds.Proposal, DossierKey = fixture.Source.Key ?? fixture.Source.Id, DraftCard = true,
                Summary = "Adds a scheduled off-host backup check. No backup left the host in the last week.",
                DraftPrompt = SectionedBrief("Add a scheduled off-host backup check."),
            }, 0, Now);

        var accepted = fixture.Lifecycle.Decide("main", item.Id, new TeamMemberItemDecision("accepted"), Now);
        var proposal = fixture.Scanner.FindJob(accepted.PromotedTaskKey!, fixture.TaskStore)!;
        Assert.Equal(item.Summary, proposal.Summary);
        CardBriefAssert.HasSummaryAndSections(proposal);

        var plan = fixture.Scanner.BuildPromoteConceptPlan(fixture.Source.Id, fixture.Source.WatchPath)!;
        var promoted = fixture.Promotion.Promote(fixture.Source, plan, new PromoteConceptRequest());
        var slice = fixture.Scanner.FindJob(Assert.Single(promoted.Created).JobId, fixture.TaskStore)!;
        Assert.Equal(SliceSummary, slice.Summary);
        CardBriefAssert.HasSummaryAndSections(slice);
    }

    [Fact]
    public void Outcomes_follow_the_item_kind_and_reject_suppresses_the_fingerprint()
    {
        var fixture = Build(TaskStates.Completed);
        var proposal = fixture.Proposal();
        var finding = fixture.Items.Upsert("main", "warden-1", "operations-warden", "occ-1",
            Draft() with { FingerprintKey = "finding" }, 0, Now);

        Assert.Throws<ArgumentException>(() => fixture.Lifecycle.Decide("main", proposal.Id, new TeamMemberItemDecision("resolved"), Now));
        Assert.Throws<ArgumentException>(() => fixture.Lifecycle.Decide("main", finding.Id, new TeamMemberItemDecision("accepted"), Now));
        Assert.Throws<KeyNotFoundException>(() => fixture.Lifecycle.Decide("main", "pit_missing", new TeamMemberItemDecision("resolved"), Now));
        Assert.Equal("resolved", fixture.Lifecycle.Decide("main", finding.Id, new TeamMemberItemDecision("Resolved"), Now).State);

        var rejected = fixture.Lifecycle.Decide("main", proposal.Id, new TeamMemberItemDecision("rejected", "Covered by AGT-9"), Now);
        Assert.Equal("rejected", rejected.State);
        var suppression = Assert.Single(fixture.Suppressions.Active(_root, Now));
        Assert.Equal((proposal.Fingerprint, "Covered by AGT-9"), (suppression.Fingerprint, suppression.Reason));
    }

    [Theory]
    [InlineData(TeamMemberItemKinds.DecisionRequest, "resolved")]
    [InlineData(TeamMemberItemKinds.Objection, "changed")]
    public void Answers_preserve_the_change_and_measured_result_in_the_item_record(string kind, string outcome)
    {
        var fixture = Build(TaskStates.Completed);
        var item = fixture.Items.Upsert("main", "warden-1", "operations-warden", "occ-1",
            Draft() with { Kind = kind }, 0, Now);
        var decided = fixture.Lifecycle.Decide("main", item.Id,
            new TeamMemberItemDecision(outcome, "Use a shorter restore window.", MeasuredResult: "Restored in 8 minutes."),
            Now.AddMinutes(1), "owner-1");
        var memory = TeamMemberDecisionV1.FromItem(fixture.Items.Find("main", decided.Id)!);
        Assert.Equal(new TeamMemberDecisionOutcomeV1("changed", "Use a shorter restore window.", "owner-1", Now.AddMinutes(1)),
            memory.OwnerDecision);
        Assert.Equal("Restored in 8 minutes.", memory.MeasuredResult);
    }

    [Fact]
    public void Deferred_proposal_records_a_review_date_and_can_be_decided_again()
    {
        var fixture = Build(TaskStates.Completed);
        var item = fixture.Proposal();

        Assert.Throws<ArgumentException>(() => fixture.Lifecycle.Decide("main", item.Id,
            new TeamMemberItemDecision("deferred", null, Now.AddMinutes(-1)), Now));
        var deferred = fixture.Lifecycle.Decide("main", item.Id, new TeamMemberItemDecision("deferred"), Now);
        Assert.Equal(("deferred", Now.AddDays(7)), (deferred.State, deferred.DeferredUntilUtc));

        var redeferred = fixture.Lifecycle.Decide("main", item.Id,
            new TeamMemberItemDecision("deferred", "Next sprint", Now.AddDays(14)), Now.AddDays(1));
        Assert.Equal(Now.AddDays(14), redeferred.DeferredUntilUtc);
        var accepted = fixture.Lifecycle.Decide("main", item.Id, new TeamMemberItemDecision("accepted"), Now.AddDays(2));
        Assert.Equal(("accepted", (DateTime?)null), (accepted.State, accepted.DeferredUntilUtc));
        Assert.NotNull(accepted.PromotedTaskKey);
    }

    [Fact]
    public void Accept_needs_a_reviewed_concept_dossier()
    {
        var fixture = Build(TaskStates.Backlog);
        var item = fixture.Proposal();
        Assert.Equal("proposal-dossier-not-reviewed", Assert.Throws<TeamMemberDecisionConflictException>(() =>
            fixture.Lifecycle.Decide("main", item.Id, new TeamMemberItemDecision("accepted"), Now)).Code);

        var orphan = fixture.Items.Upsert("main", "warden-1", "operations-warden", "occ-1",
            Draft() with { Kind = TeamMemberItemKinds.Proposal, DossierKey = "AGT-404", FingerprintKey = "orphan" }, 0, Now);
        Assert.Equal("proposal-dossier-unavailable", Assert.Throws<TeamMemberDecisionConflictException>(() =>
            fixture.Lifecycle.Decide("main", orphan.Id, new TeamMemberItemDecision("accepted"), Now)).Code);
        Assert.Equal("draft", fixture.Items.Find("main", item.Id)!.State);
    }

    [Fact]
    public void The_owner_accepts_an_environment_proposal_without_promoting_a_dossier_card()
    {
        var fixture = Build(TaskStates.HumanReview);
        var item = fixture.Items.Upsert("main", PlatformRole.Id, PlatformRole.Id, "first", Draft() with
        {
            Kind = TeamMemberItemKinds.Proposal, Area = PlatformRole.Area,
            DossierSection = null, DraftTitle = null, DraftPrompt = null,
            EnvironmentPaths = ["clusters/hosting/infrastructure/k3s/upgrade.yaml"],
        }, 0, Now);
        var decision = new TeamMemberItemDecision("accepted");
        Assert.Equal("platform-owner-approval-required", Assert.Throws<TeamMemberDecisionConflictException>(() =>
            fixture.Lifecycle.Decide("main", item.Id, decision, Now, "manager", managerId: "manager")).Code);
        Assert.Equal("draft", fixture.Items.Find("main", item.Id)?.State);
        var accepted = fixture.Lifecycle.Decide("main", item.Id, decision, Now, "owner");
        Assert.Equal("accepted", accepted.State);
        Assert.Equal("owner", accepted.DecisionOutcome?.Actor);
        Assert.Equal(item.EnvironmentPaths, accepted.EnvironmentPaths);
        Assert.Null(accepted.PromotedTaskKey);
    }

    private static TeamMemberItemDraftV1 Draft() => new(TeamMemberItemKinds.Finding, "Backup gap",
        "No off-host backup was found.", "Concept project", [new TeamMemberEvidenceV1("case:one", true)],
        4, 3, 0.8, "backup-gap", DossierSection: "plan", DraftTitle: "Add backup check",
        DraftPrompt: "Add a scheduled off-host backup check.");

    private const string SliceSummary = "Adds the delivery API endpoint. The Dossier recommends it as the first slice.";

    private static string SectionedBrief(string work) =>
        $"## Goal\n\n{work}\n\n## Why\n\nThe Dossier found the gap.\n\n## Do\n\n1. {work}\n\n"
        + "## Not in this card\n\nOther slices.\n\n## Acceptance\n\n- A test covers the change.";

    private sealed record Fixture(TeamMemberProposalLifecycle Lifecycle, TeamMemberItemStore Items,
        WatcherSuppressionStore Suppressions, TaskScannerService Scanner, TaskInfo Source, string TaskStore,
        ConceptPromotionService Promotion, StudioDecisionStore Records, ImprovementLossStore Losses, string ProjectId,
        TaskMutationService Mutations, ImprovementLessonService Lessons)
    {
        public TaskInfo ClosedCheck()
        {
            var id = Mutations.CreateJob(new CreateTaskRequest { Id = "measured", Title = "Measured change", WatchPath = TaskStore })!;
            Mutations.WriteImprovement(Scanner.FindJob(id, TaskStore)!, new TaskImprovement
            {
                LossKey = "coding.build", TargetMinutesPerCard = 20,
                Effect = new TaskImprovementEffect { LiveSince = Now.AddDays(-9), Outcome = "worse", Reason = "The value rose." },
            });
            return Scanner.FindJob(id, TaskStore)!;
        }

        public TeamMemberItemV1 LessonProposal(TaskInfo card) => Items.Upsert("main", "scout-1", ImprovementScoutRole.Id, "occ-1", Draft() with
        {
            Kind = TeamMemberItemKinds.Proposal, DossierKey = Source.Key ?? Source.Id, DraftCard = true,
            Lesson = new(card.Key ?? card.Id, "taken-back", "The value rose."),
        }, 0, Now);

        public TeamMemberItemV1 Proposal() => Items.Upsert("main", "warden-1", "operations-warden", "occ-1",
            Draft() with { Kind = TeamMemberItemKinds.Proposal, DossierKey = Source.Key ?? Source.Id, DraftCard = true }, 0, Now);
    }

    private Fixture Build(string sourceState)
    {
        var repository = Path.Combine(_root, "repository");
        var taskStore = Path.Combine(_root, "tasks");
        Directory.CreateDirectory(repository);
        Directory.CreateDirectory(taskStore);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["WatchPaths:0:Name"] = "Concept project",
            ["WatchPaths:0:Path"] = taskStore,
            ["WatchPaths:0:RootPath"] = repository,
            ["WatchPaths:0:RepositoryPath"] = repository,
        }).Build();
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
        new TaskStateMachine(scanner, NullLogger<TaskStateMachine>.Instance).EnsureStateFoldersAndMigrate();
        var clients = new ClientIdentityStore(config, NullLogger<ClientIdentityStore>.Instance);
        clients.EnsureLoaded();
        var mutations = new TaskMutationService(scanner, clients,
            new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance),
            new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance), NullLogger<TaskMutationService>.Instance);
        var sourceId = mutations.CreateJob(new CreateTaskRequest
        {
            Id = "concept-source", Title = "Concept source", Mode = TaskModes.Concept,
            RequiresIntegration = false, WatchPath = taskStore, TargetState = sourceState,
        })!;
        var source = scanner.FindJob(sourceId, taskStore)!;
        var directory = ConceptWorkbenchContract.CreateScaffold(repository, "delivery-flow", "Delivery flow",
            "Approved delivery design.", source.Key ?? source.Id);
        var descriptorPath = Path.Combine(directory, "workbench.json");
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        var descriptor = JsonSerializer.Deserialize<ConceptWorkbenchDescriptor>(File.ReadAllText(descriptorPath), web)! with
        {
            ImplementationTasks = [new ConceptImplementationTask
            {
                Title = "Implement delivery API", Summary = SliceSummary, PromptMarkdown = SectionedBrief("Add the endpoint."),
            }],
        };
        File.WriteAllText(descriptorPath, JsonSerializer.Serialize(descriptor, web));
        Assert.True(ConceptWorkbenchStore.Write(source.FolderPath, new ConceptWorkbenchRecord
        {
            RepoRelativeDirectory = "docs/delivery-flow",
            RepoRelativeEntrypoint = "docs/delivery-flow/index.html",
            Title = descriptor.Title,
            PublishedAt = Now,
        }));
        var promotion = new ConceptPromotionService(scanner, mutations,
            new ManagedRepositoryMutationService(new GitService(NullLogger<GitService>.Instance, scanner, config)),
            new WorkbenchChangeNotifier(NullLogger<WorkbenchChangeNotifier>.Instance),
            NullLogger<ConceptPromotionService>.Instance);
        var records = new StudioDecisionStore(config, new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance));
        var items = new TeamMemberItemStore(config, records);
        var suppressions = new WatcherSuppressionStore(NullLogger<WatcherSuppressionStore>.Instance);
        var projects = new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance);
        var project = projects.EnsureProjectForStorage(taskStore, "Concept project", DefaultWorkspace.Id);
        var losses = new ImprovementLossStore(Path.Combine(_root, "losses"), NullLogger<ImprovementLossStore>.Instance);
        var improvements = new ImprovementEffectService(losses, new ImprovementLiveTimes(null!), scanner, mutations, null!,
            NullLogger<ImprovementEffectService>.Instance);
        var lessons = new ImprovementLessonService(mutations, scanner, projects,
            new AgentStudio.Security.AccessSecurityStore(config, NullLogger<AgentStudio.Security.AccessSecurityStore>.Instance),
            new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Now));
        return new Fixture(new TeamMemberProposalLifecycle(items, suppressions, scanner, promotion, config, null, improvements, projects, lessons),
            items, suppressions, scanner, source, taskStore, promotion, records, losses, project.Id, mutations, lessons);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }
}
