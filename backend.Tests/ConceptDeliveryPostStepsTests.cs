using System.Diagnostics;
using System.Text.Json;
using AgentStudio.Clients;
using AgentStudio.Git;
using AgentStudio.Pipeline;
using AgentStudio.Prompts;
using AgentStudio.Registry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-3696: the concept post-steps around a Remote delivery's task-branch
/// merge. Dossier placement refuses an uncontained delivery before anything
/// is merged; an integrated Dossier gets its placement record, concept review
/// and sight-review marker; promotion reads the integrated commit when the
/// developer checkout does not carry the Dossier.
/// </summary>
public sealed class ConceptDeliveryPostStepsTests : IDisposable
{
    private const string Topic = "delivery-contract";
    private const string Entrypoint = "docs/" + Topic + "/index.html";
    private const string CardKey = "AGT-9001";
    private const string CardId = "concept-delivery";
    private static readonly DateTimeOffset Now = new(2026, 11, 10, 8, 0, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "concept-post-steps-" + Guid.NewGuid().ToString("N"));
    private readonly string _repository;
    private readonly string _taskStore;
    private readonly TaskScannerService _scanner;
    private readonly GitService _git;
    private readonly PipelineExecutionLog _pipeline;
    private readonly ConceptDeliveryPostSteps _steps;
    private readonly ConceptDeliveryPostSteps _stepsWithPromotion;

    public ConceptDeliveryPostStepsTests()
    {
        _repository = Path.Combine(_root, "repository");
        _taskStore = Path.Combine(_root, "tasks");
        Directory.CreateDirectory(_repository);
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(_taskStore, state));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["WatchPaths:0:Name"] = "Project",
            ["WatchPaths:0:Path"] = _taskStore,
            ["WatchPaths:0:RootPath"] = _repository,
            ["WatchPaths:0:RepositoryPath"] = _repository,
        }).Build();
        _scanner = new TaskScannerService(
            config,
            NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
        _git = new GitService(NullLogger<GitService>.Instance, _scanner, config);
        _pipeline = new PipelineExecutionLog(TokenTestServices.Pricing(), NullLogger<PipelineExecutionLog>.Instance);
        _steps = new ConceptDeliveryPostSteps(
            _git,
            _scanner,
            _pipeline,
            new TimelineLog(NullLogger<TimelineLog>.Instance),
            NullLogger<ConceptDeliveryPostSteps>.Instance);
        var clients = new ClientIdentityStore(config, NullLogger<ClientIdentityStore>.Instance);
        clients.EnsureLoaded();
        var mutations = new TaskMutationService(_scanner, clients,
            new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance),
            new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance), NullLogger<TaskMutationService>.Instance);
        var promotion = new ConceptPromotionService(_scanner, mutations,
            new ManagedRepositoryMutationService(_git),
            new WorkbenchChangeNotifier(NullLogger<WorkbenchChangeNotifier>.Instance),
            NullLogger<ConceptPromotionService>.Instance,
            _pipeline);
        _stepsWithPromotion = new ConceptDeliveryPostSteps(
            _git,
            _scanner,
            _pipeline,
            new TimelineLog(NullLogger<TimelineLog>.Instance),
            NullLogger<ConceptDeliveryPostSteps>.Instance,
            promotion: promotion);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) { SilentCatch.Note(ex, "ConceptDeliveryPostStepsTests cleanup is best-effort."); }
    }

    [Fact]
    public async Task Contained_dossier_is_merged_then_recorded_reviewed_and_parked_for_sight_review()
    {
        var resultSha = SeedDelivery(touchProductCode: false);
        var card = SeedCard();
        var merges = 0;

        var result = await _steps.IntegrateAsync(card, Request(resultSha), () =>
        {
            merges++;
            return Task.FromResult(MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Merged, MergeIntoDevelop(resultSha)));
        });

        Assert.Equal(1, merges);
        Assert.Equal(MergeIntoIntegrationOutcome.Merged, result.Outcome);
        Assert.Null(result.PostStepParkReason);
        Assert.Null(RemoteDeliveryParkReason.For(result));
        var record = ConceptWorkbenchStore.Read(card.FolderPath);
        Assert.NotNull(record);
        Assert.Equal("docs/" + Topic, record!.RepoRelativeDirectory);
        Assert.Equal(Entrypoint, record.RepoRelativeEntrypoint);
        Assert.Equal(result.MergedSha, record.CommitSha);
        var steps = _pipeline.Read(card.FolderPath)!.Steps.ToDictionary(step => step.StepId);
        Assert.Equal(PipelineStepStatus.Passed, steps[PipelineCatalogue.ConceptWorkbenchPlacementStepId].Status);
        Assert.Equal(PipelineStepStatus.Passed, steps[PipelineCatalogue.ConceptReviewStepId].Status);
        Assert.Equal(PipelineStepStatus.Running, steps[PipelineCatalogue.ConceptSightReviewGateStepId].Status);
        Assert.Equal(SteerPendingKinds.ConceptSightReview, SteerPendingMarker.TryRead(card.FolderPath)?.Kind);
    }

    private const string IndexPath = "docs/start/README.md";
    private const string ExistingRow = "| Existing | [Page](../existing/index.html) |\n";
    private const string OwnRow = "| [Delivery](../" + Topic + "/index.html) | Dossier |\n";

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(ExistingRow + OwnRow, null)]
    [InlineData(OwnRow + ExistingRow, null)]
    [InlineData(OwnRow + ExistingRow + "| [Section](../delivery-contract/index.html#details) | Details |\n", null)]
    [InlineData(ExistingRow + "| [Delivery | Dossier](../delivery-contract/index.html) |\n", IndexPath)]
    [InlineData(ExistingRow + "| Delivery | [Dossier](../delivery-contract/index.html) |\n", IndexPath)]
    [InlineData("| Edited | [Page](../existing/index.html) |\n" + OwnRow, IndexPath)]
    [InlineData("", IndexPath)]
    [InlineData(ExistingRow + "| [Page](../other/index.html) | Another |\n", IndexPath)]
    [InlineData(ExistingRow + "| Mixed | [Own](../delivery-contract/index.html) [Other](../other/index.html) |\n", IndexPath)]
    [InlineData(ExistingRow + "See [Dossier](../delivery-contract/index.html)\n", IndexPath)]
    [InlineData(ExistingRow + OwnRow + "Also read this.\n", IndexPath)]
    [InlineData(ExistingRow + "| [Page](../delivery-contract/../other/index.html) | Escape |\n", IndexPath)]
    [InlineData(ExistingRow + OwnRow, "docs/file.md")]
    [InlineData(ExistingRow + OwnRow, "docs/second/index.html")]
    [InlineData(ExistingRow + OwnRow, "docs/start/other.md")]
    public async Task Concept_review_and_placement_agree_on_the_committed_index_diff(string rows, string? refusedFile)
    {
        var sha = SeedDelivery(touchProductCode: false, rows, refusedFile == IndexPath ? null : refusedFile);
        await AssertReviewAndPlacementAsync(sha, [Entrypoint], refusedFile);
    }

    [Theory]
    [Trait("Category", "MachineBound")]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Review_and_placement_agree_when_a_later_round_restores_the_index_or_breaks_the_header(int? insertBeforeLine)
    {
        var firstRound = SeedDelivery(touchProductCode: false, ExistingRow + OwnRow);
        Git("checkout", "task/concept-delivery");
        Git("restore", "--source=develop", IndexPath);
        if (insertBeforeLine is { } line)
        {
            var path = Path.Combine(_repository, IndexPath);
            var original = File.ReadAllLines(path).ToList();
            original.Insert(line, OwnRow.TrimEnd());
            File.WriteAllLines(path, original);
        }
        Git("commit", "-am", "revise index");
        var sha = Git("rev-parse", "HEAD");
        var pickup = _git.ChangedPathsAgainstMergeBase(_repository, firstRound, sha);
        Assert.NotNull(pickup);
        Assert.Equal(IndexPath, Assert.Single(pickup));
        Git("checkout", "main");

        await AssertReviewAndPlacementAsync(sha, pickup, insertBeforeLine is null ? null : IndexPath);
    }

    private async Task AssertReviewAndPlacementAsync(string sha, IReadOnlyList<string> pickup, string? refusedFile)
    {
        var card = SeedCard();
        var plan = ReviewPlan(card, sha, pickup);
        var result = await _steps.IntegrateAsync(card, Request(sha), () =>
        {
            Assert.Null(refusedFile);
            return Task.FromResult(MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Merged, MergeIntoDevelop(sha)));
        });

        if (refusedFile is null)
        {
            Assert.Null(result.PostStepParkReason);
            Assert.Equal(Entrypoint, ConceptWorkbenchStore.Read(card.FolderPath)?.RepoRelativeEntrypoint);
            Assert.Equal(SteerPendingKinds.ConceptSightReview, SteerPendingMarker.TryRead(card.FolderPath)?.Kind);
            AssertDossierPlan(plan);
        }
        else
        {
            Assert.Equal(MergeIntoIntegrationOutcome.Error, result.Outcome);
            Assert.Contains(refusedFile, RemoteDeliveryParkReason.For(result));
            Assert.Contains(plan.Commands, command => command.Aspect == "build-tests");
            Assert.Null(ConceptWorkbenchStore.Read(card.FolderPath));
        }
    }

    [Fact]
    public async Task Delivery_that_changes_product_code_is_refused_before_the_merge()
    {
        var resultSha = SeedDelivery(touchProductCode: true);
        var card = SeedCard();
        var merges = 0;

        var result = await _steps.IntegrateAsync(card, Request(resultSha), () =>
        {
            merges++;
            return Task.FromResult(MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Merged));
        });

        Assert.Equal(0, merges);
        Assert.Equal(MergeIntoIntegrationOutcome.Error, result.Outcome);
        Assert.Equal(AcceptedIntegrationFailureCodes.ConceptDossierRejected, result.FailureCode);
        var reason = RemoteDeliveryParkReason.For(result);
        Assert.StartsWith(ConceptDeliveryPostSteps.PlacementParkPrefix, reason);
        Assert.Contains("src/product.cs", reason);
        Assert.Null(ConceptWorkbenchStore.Read(card.FolderPath));
        Assert.Null(SteerPendingMarker.TryRead(card.FolderPath));
        var placement = _pipeline.Read(card.FolderPath)!.Steps
            .Single(step => step.StepId == PipelineCatalogue.ConceptWorkbenchPlacementStepId);
        Assert.Equal(PipelineStepStatus.Failed, placement.Status);
        Assert.Equal(AcceptedIntegrationFailureCodes.ConceptDossierRejected, placement.FailureCode);
        var merge = _pipeline.Read(card.FolderPath)!.Steps
            .Single(step => step.StepId == PipelineCatalogue.MergeIntoDevelopStepId);
        var failure = AcceptedIntegrationFailurePolicy.Classify(
            merge.Status, merge.Verdict, merge.Reason, merge.VerdictSummary, merge.FailureCode)!;
        Assert.Equal(AcceptedIntegrationFailureCodes.ConceptDossierRejected, failure.Code);
        Assert.Equal("Dossier placement failed", failure.Label);
        Assert.StartsWith(ConceptDeliveryPostSteps.PlacementParkPrefix, failure.Reason);
    }

    /// <summary>
    /// AGT-3964 (AGT-3951): the runner merges the current develop into the
    /// concept branch at the start of every round. Develop's own files and its
    /// other Dossiers then arrive through that merge. The Studio lane and the
    /// origin tracking ref still lag, so a diff against them counted develop's
    /// history as the concept's change and refused the delivery.
    /// </summary>
    [Fact]
    public async Task Concept_branch_that_merged_develop_between_rounds_is_placed()
    {
        var resultSha = SeedDeliveryThatMergedDevelopBetweenRounds(touchProductCode: false);
        var card = SeedCard();
        var merges = 0;

        var result = await _steps.IntegrateAsync(card, Request(resultSha), () =>
        {
            merges++;
            return Task.FromResult(MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Merged, MergeIntoDevelop(resultSha)));
        });

        Assert.True(result.PostStepParkReason is null, result.PostStepParkReason);
        Assert.Equal(1, merges);
        Assert.Equal("docs/" + Topic, ConceptWorkbenchStore.Read(card.FolderPath)?.RepoRelativeDirectory);
        var placement = _pipeline.Read(card.FolderPath)!.Steps
            .Single(step => step.StepId == PipelineCatalogue.ConceptWorkbenchPlacementStepId);
        Assert.Equal(PipelineStepStatus.Passed, placement.Status);
    }

    [Fact]
    public async Task Concept_branch_that_merged_develop_still_refuses_its_own_product_change()
    {
        var resultSha = SeedDeliveryThatMergedDevelopBetweenRounds(touchProductCode: true);
        var card = SeedCard();

        var result = await _steps.IntegrateAsync(card, Request(resultSha),
            () => throw new InvalidOperationException("A refused delivery must not merge."));

        var reason = RemoteDeliveryParkReason.For(result);
        Assert.Equal(AcceptedIntegrationFailureCodes.ConceptDossierRejected, result.FailureCode);
        Assert.Contains("src/product.cs", reason);
        Assert.DoesNotContain("src/develop-only.cs", reason);
        Assert.DoesNotContain("found 2 topic directories", reason);
    }

    private static void AssertDossierPlan(AgentStudio.TaskServer.Contracts.ReviewPlanDto plan)
    {
        Assert.Equal(["concept-fit"], plan.RequiredAspects);
        Assert.Equal(RemoteReviewPlanBuilder.ConceptDossierSkipReason("docs/" + Topic),
            Assert.Single(plan.SkippedAspects!, item => item.Aspect == "build-tests").Reason);
    }

    private AgentStudio.TaskServer.Contracts.ReviewPlanDto ReviewPlan(
        TaskInfo card, string sha, IReadOnlyList<string> pickup)
    {
        var config = new ConfigurationBuilder().Build();
        var prompts = new RuntimePromptService(config, NullLogger<RuntimePromptService>.Instance);
        var aspects = new AspectRunnerService(prompts, NullLogger<AspectRunnerService>.Instance);
        return new RemoteReviewPlanBuilder(aspects, config, _git).Build(
            card, _repository, null, "refs/heads/develop", sha, changedFiles: pickup,
            immutableResultRef: "task/concept-delivery");
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Review_and_placement_use_the_lane_when_local_develop_lags_origin_and_the_lane()
    {
        SeedDeliveryThatMergedDevelopBetweenRounds(touchProductCode: false);
        Git("fetch", "origin", "develop");
        Git("checkout", "-b", "lane", "origin/develop");
        File.WriteAllText(Path.Combine(_repository, "src/lane.cs"), "// lane\n");
        Git("add", "--all");
        Git("commit", "-m", "integration lane advances beyond origin");
        Git("update-ref", GitService.IntegrationLaneRef("develop"), "HEAD");
        Git("checkout", "task/concept-delivery");
        Git("merge", "--no-ff", "-m", "merge integration lane", "lane");
        var sha = Git("rev-parse", "HEAD");
        Git("checkout", "main");

        await AssertReviewAndPlacementAsync(sha, ["src/lane.cs"], null);
    }

    [Fact]
    public async Task Dossier_not_named_by_the_card_results_is_refused_with_the_missing_reference()
    {
        var resultSha = SeedDelivery(touchProductCode: false);
        var card = SeedCard(writeReferences: false);

        var result = await _steps.IntegrateAsync(card, Request(resultSha),
            () => throw new InvalidOperationException("A refused delivery must not merge."));

        Assert.Contains("results/deliverables.md must name the dossier path.", result.PostStepParkReason);
    }

    [Fact]
    public Task Replayed_integration_of_an_already_merged_dossier_is_not_refused()
        => AssertReplayAsync(OwnRow, allowed: true);

    [Fact]
    [Trait("Category", "MachineBound")]
    public Task Replayed_integration_keeps_tool_gates_for_a_link_spanning_two_cells()
        => AssertReplayAsync("| [Delivery | Dossier](../delivery-contract/index.html) |\n", allowed: false);

    private async Task AssertReplayAsync(string row, bool allowed)
    {
        var resultSha = SeedDelivery(touchProductCode: false, ExistingRow + row);
        var baseSha = Git("rev-parse", "main");
        var mergedSha = MergeIntoDevelop(resultSha);
        var card = SeedCard();
        ReviewSubjectStore.Write(card.FolderPath, new ReviewSubjectRecord
        {
            TaskKey = CardKey, RunAttemptId = "run-1", AttemptChainId = "chain-1",
            Project = "Project", Repository = "repo", ResultSha = resultSha, BaseSha = baseSha,
            CompletedAtUtc = Now,
        });

        var plan = ReviewPlan(card, resultSha, []);
        var result = await _steps.IntegrateAsync(card, Request(resultSha), () =>
        {
            Assert.True(allowed);
            return Task.FromResult(MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.AlreadyMerged)
                with { ContainmentSha = mergedSha });
        });

        if (!allowed)
        {
            Assert.Contains(IndexPath, RemoteDeliveryParkReason.For(result));
            Assert.Contains(plan.Commands, command => command.Aspect == "build-tests");
            Assert.Null(ConceptWorkbenchStore.Read(card.FolderPath));
            return;
        }
        Assert.Null(result.PostStepParkReason);
        Assert.Equal(mergedSha, ConceptWorkbenchStore.Read(card.FolderPath)?.CommitSha);
        AssertDossierPlan(plan);
    }

    [Fact]
    public async Task Failed_merge_is_returned_unchanged_without_placement_record()
    {
        var resultSha = SeedDelivery(touchProductCode: false);
        var card = SeedCard();
        var conflict = MergeIntoIntegrationResult.Conflicted(["docs/delivery-contract/index.html"], "conflict");

        var result = await _steps.IntegrateAsync(card, Request(resultSha), () => Task.FromResult(conflict));

        Assert.Same(conflict, result);
        Assert.Null(ConceptWorkbenchStore.Read(card.FolderPath));
    }

    [Fact]
    public async Task Promotion_reads_the_placed_copy_when_the_checkout_lacks_the_dossier()
    {
        var resultSha = SeedDelivery(touchProductCode: false);
        var card = SeedCard();
        await _steps.IntegrateAsync(card, Request(resultSha), () => Task.FromResult(
            MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.Merged, MergeIntoDevelop(resultSha))));
        Assert.False(File.Exists(Path.Combine(_repository, Entrypoint)));

        var plan = _scanner.BuildPromoteConceptPlan(CardId, _taskStore);

        Assert.NotNull(plan);
        Assert.Equal(Entrypoint, plan!.Source.RepoRelativePath);
        Assert.Single(plan.Items);
        File.Delete(Path.Combine(ConceptWorkbenchStore.SnapshotRoot(card.FolderPath), "docs", Topic, "workbench.json"));
        Assert.Null(_scanner.BuildPromoteConceptPlan(CardId, _taskStore));
    }

    /// <summary>
    /// Owner decision E7: a single UI wish with at most five cards and no open
    /// decision is a card with an attached page, not a Dossier.
    /// </summary>
    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Small_story_attaches_its_page_creates_child_cards_and_no_dossier()
    {
        var resultSha = SeedSmallStoryDelivery();
        var card = SeedCard(writeReferences: false);
        WriteSmallStory(card.FolderPath, cards: 2);
        var merges = 0;
        Task<MergeIntoIntegrationResult> Merge()
        {
            merges++;
            return Task.FromResult(MergeIntoIntegrationResult.Of(MergeIntoIntegrationOutcome.AlreadyMerged)
                with { ContainmentSha = resultSha });
        }

        var result = await _stepsWithPromotion.IntegrateAsync(card, Request(resultSha), Merge);

        Assert.True(result.PostStepParkReason is null, result.PostStepParkReason);
        Assert.Equal(1, merges);
        Assert.False(Directory.Exists(Path.Combine(_repository, "docs")));
        Assert.Null(ConceptWorkbenchStore.Read(card.FolderPath));
        var summary = TaskEndpointHelpers.BuildConceptDossierSummary(card)!;
        Assert.True(summary.NoDossierNeeded);
        Assert.Null(summary.RepoRelativePath);
        Assert.Equal(ConceptSmallStoryContract.Reason, summary.NoDossierReason);
        Assert.Equal("results/small-story.html", summary.AttachedPage);

        var children = SpawnedTaskLedger.Read(card.FolderPath);
        Assert.Equal(2, children.Count);
        var first = _scanner.FindJob(children[0].TargetJobId!, _taskStore)!;
        var second = _scanner.FindJob(children[1].TargetJobId!, _taskStore)!;
        Assert.Equal("Story card 1", first.Title);
        Assert.Equal(TaskModes.Coding, first.Mode);
        Assert.Equal(TaskStates.Preparation, first.State);
        Assert.Null(first.Dossier);
        Assert.Contains(CardKey, first.References.RelatedTo);
        Assert.Contains("results/small-story.html", File.ReadAllText(Path.Combine(first.FolderPath, "prompt.md")));
        Assert.Contains(second.References.DependsOn, edge => edge.Key == first.Key);
        Assert.True(ConceptPromotionService.HasPromotedSlices(card.FolderPath));

        var steps = _pipeline.Read(card.FolderPath)!.Steps.ToDictionary(step => step.StepId);
        Assert.Equal("small-story-attached", steps[PipelineCatalogue.ConceptWorkbenchPlacementStepId].Verdict);
        Assert.Equal(PipelineStepStatus.Passed, steps[PipelineCatalogue.ConceptWorkbenchPlacementStepId].Status);
        Assert.Equal(PipelineStepStatus.Passed, steps[PipelineCatalogue.ConceptReviewStepId].Status);
        Assert.Equal(PipelineStepStatus.Passed, steps[PipelineCatalogue.ConceptPromotionStepId].Status);
        Assert.Equal(PipelineStepStatus.Running, steps[PipelineCatalogue.ConceptSightReviewGateStepId].Status);
        var marker = SteerPendingMarker.TryRead(card.FolderPath);
        Assert.Equal(SteerPendingKinds.ConceptSightReview, marker?.Kind);
        Assert.Equal(ConceptSightReviewHandoff.SmallStorySightReviewQuestion, marker?.Question);

        // Retry integration replays the same delivery without a second set of cards.
        var replay = await _stepsWithPromotion.IntegrateAsync(card, Request(resultSha), Merge);
        Assert.True(replay.PostStepParkReason is null, replay.PostStepParkReason);
        Assert.Equal(2, SpawnedTaskLedger.Read(card.FolderPath).Count);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Small_story_with_more_than_five_cards_is_refused_before_the_merge()
    {
        var resultSha = SeedSmallStoryDelivery();
        var card = SeedCard(writeReferences: false);
        WriteSmallStory(card.FolderPath, cards: ConceptSmallStoryContract.MaxCards + 1);

        var result = await _stepsWithPromotion.IntegrateAsync(card, Request(resultSha),
            () => throw new InvalidOperationException("A refused delivery must not merge."));

        Assert.Equal(AcceptedIntegrationFailureCodes.ConceptDossierRejected, result.FailureCode);
        Assert.Contains("at most 5 cards", RemoteDeliveryParkReason.For(result));
        Assert.Empty(SpawnedTaskLedger.Read(card.FolderPath));
        Assert.False(AgentStudio.Tasks.ConceptDossierContract.Read(card.FolderPath).NoDossierNeeded);
    }

    [Fact]
    [Trait("Category", "MachineBound")]
    public async Task Empty_concept_delivery_without_a_small_story_is_still_refused()
    {
        var resultSha = SeedSmallStoryDelivery();
        var card = SeedCard(writeReferences: false);

        var result = await _stepsWithPromotion.IntegrateAsync(card, Request(resultSha),
            () => throw new InvalidOperationException("A refused delivery must not merge."));

        Assert.Contains("The concept run produced no Dossier files.", RemoteDeliveryParkReason.For(result));
    }

    [Fact]
    public void Concept_fit_material_of_a_small_story_carries_its_declaration_and_page()
    {
        var card = SeedCard(writeReferences: false);
        WriteSmallStory(card.FolderPath, cards: 1);

        var material = AgentStudio.Review.ConceptDossierReviewMaterial.Render(card.FolderPath, changedDirectory: null);

        Assert.Contains("This delivery is a small story", material);
        Assert.Contains("\"title\":\"Deck icon\"", material);
        Assert.Contains("<h1>Deck icon</h1>", material);
        Assert.DoesNotContain("Contract findings", material);
    }

    [Fact]
    public void Concept_card_selection_ignores_coding_cards()
    {
        SeedCard();
        Assert.NotNull(_steps.ConceptCard(Request(new string('a', 40))));
        Assert.Null(_steps.ConceptCard(Request(new string('a', 40)) with { JobId = "missing" }));
    }

    private RemoteDeliveryIntegrationRequest Request(string resultSha) => new(
        "Project", CardId, Path.Combine(_taskStore, TaskStates.AutoReview, CardId), _taskStore,
        "develop", "merge", PipelineTypes.Task, Now, ReviewedResultSha: resultSha);

    /// <summary>
    /// main stays checked out; develop is the integration line and the
    /// delivery branch carries the Dossier commit.
    /// </summary>
    private string SeedDelivery(bool touchProductCode, string? rows = null, string? extraPath = null)
    {
        Git("init", "--initial-branch=main");
        Git("config", "user.name", "Concept Test");
        Git("config", "user.email", "concept@example.invalid");
        File.WriteAllText(Path.Combine(_repository, "README.md"), "seed\n");
        const string header = "| Topic | Start here |\n| --- | --- |\n";
        if (rows is not null)
        {
            Directory.CreateDirectory(Path.Combine(_repository, "docs/start"));
            File.WriteAllText(Path.Combine(_repository, IndexPath), header + ExistingRow);
            File.WriteAllText(Path.Combine(_repository, "package.json"), "{\"scripts\":{\"test\":\"node --test\"}}");
        }
        Git("add", "--all");
        Git("commit", "-m", "seed");
        Git("branch", "develop");
        Git("checkout", "-b", "task/concept-delivery");
        var dossier = ConceptWorkbenchContract.CreateScaffold(
            _repository, Topic, "Delivery contract", "How a concept is delivered.", CardKey);
        AddImplementationTask(Path.Combine(dossier, ConceptWorkbenchContract.DescriptorFileName));
        if (rows is not null)
            File.WriteAllText(Path.Combine(_repository, IndexPath), header + rows);
        if (extraPath is not null)
        {
            var file = Path.Combine(_repository, extraPath);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "second file");
        }
        if (touchProductCode)
        {
            Directory.CreateDirectory(Path.Combine(_repository, "src"));
            File.WriteAllText(Path.Combine(_repository, "src", "product.cs"), "// product\n");
        }
        Git("add", "--all");
        Git("commit", "-m", "concept dossier");
        var sha = Git("rev-parse", "HEAD");
        Git("checkout", "main");
        return sha;
    }

    /// <summary>
    /// Round one writes the Dossier on a branch cut from develop. Develop then
    /// moves on origin (a product file and another Dossier) while the Studio
    /// lane and the origin tracking ref keep the old tip. Round two merges the
    /// new develop into the concept branch and revises the Dossier.
    /// </summary>
    private string SeedDeliveryThatMergedDevelopBetweenRounds(bool touchProductCode)
    {
        Git("init", "--initial-branch=main");
        Git("config", "user.name", "Concept Test");
        Git("config", "user.email", "concept@example.invalid");
        File.WriteAllText(Path.Combine(_repository, "README.md"), "seed\n");
        Git("add", "--all");
        Git("commit", "-m", "seed");
        Git("branch", "develop");
        var origin = Path.Combine(_root, "origin.git");
        Git("init", "--bare", "--initial-branch=main", origin);
        Git("remote", "add", "origin", origin);
        Git("push", "origin", "main", "develop");
        var staleTip = Git("rev-parse", "develop");
        Git("update-ref", GitService.IntegrationLaneRef("develop"), staleTip);

        Git("checkout", "-b", "task/concept-delivery", "develop");
        var dossier = ConceptWorkbenchContract.CreateScaffold(
            _repository, Topic, "Delivery contract", "How a concept is delivered.", CardKey);
        AddImplementationTask(Path.Combine(dossier, ConceptWorkbenchContract.DescriptorFileName));
        Git("add", "--all");
        Git("commit", "-m", "concept dossier round 1");

        Git("checkout", "-b", "develop-moves", staleTip);
        Directory.CreateDirectory(Path.Combine(_repository, "src"));
        File.WriteAllText(Path.Combine(_repository, "src", "develop-only.cs"), "// develop\n");
        ConceptWorkbenchContract.CreateScaffold(
            _repository, "other-topic", "Other topic", "A Dossier that develop already carries.", "AGT-9002");
        Git("add", "--all");
        Git("commit", "-m", "develop moves on");
        var movedDevelop = Git("rev-parse", "HEAD");
        Git("push", "origin", "develop-moves:develop");
        // The Studio has not fetched since: only origin knows the new tip.
        Git("update-ref", "refs/remotes/origin/develop", staleTip);

        Git("checkout", "task/concept-delivery");
        Git("branch", "-D", "develop-moves");
        Git("merge", "--no-ff", "-m", "Merge develop at round start", movedDevelop);
        File.AppendAllText(Path.Combine(dossier, ConceptWorkbenchContract.EntryFileName), "\n<!-- round 2 -->\n");
        if (touchProductCode)
            File.WriteAllText(Path.Combine(_repository, "src", "product.cs"), "// product\n");
        Git("add", "--all");
        Git("commit", "-m", "concept dossier round 2");
        var sha = Git("rev-parse", "HEAD");
        Git("checkout", "main");
        return sha;
    }

    /// <summary>A concept round that commits nothing to the repository.</summary>
    private string SeedSmallStoryDelivery()
    {
        Git("init", "--initial-branch=main");
        Git("config", "user.name", "Concept Test");
        Git("config", "user.email", "concept@example.invalid");
        File.WriteAllText(Path.Combine(_repository, "README.md"), "seed\n");
        Git("add", "--all");
        Git("commit", "-m", "seed");
        Git("branch", "develop");
        return Git("rev-parse", "develop");
    }

    private static void WriteSmallStory(string folder, int cards)
    {
        var results = Path.Combine(folder, "results");
        Directory.CreateDirectory(results);
        File.WriteAllText(Path.Combine(results, "small-story.html"),
            "<!DOCTYPE html><html><body><h1>Deck icon</h1><p>Mockup and options.</p></body></html>");
        var story = new ConceptSmallStory
        {
            Title = "Deck icon",
            Summary = "Give the deck its own icon.",
            Page = "results/small-story.html",
            Cards = Enumerable.Range(1, cards).Select(index => new ConceptImplementationTask
            {
                Id = $"card-{index}",
                Title = $"Story card {index}",
                PromptMarkdown = $"Change the deck icon, part {index}.",
                DependsOn = index == 1 ? [] : ["card-1"],
            }).ToList(),
        };
        File.WriteAllText(Path.Combine(results, "small-story.json"),
            JsonSerializer.Serialize(story, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    /// <summary>A merge commit on develop that leaves the main checkout untouched.</summary>
    private string MergeIntoDevelop(string resultSha)
    {
        var merge = Git("commit-tree", resultSha + "^{tree}", "-p", "develop", "-p", resultSha, "-m", "merge concept");
        Git("update-ref", "refs/heads/develop", merge);
        return merge;
    }

    private TaskInfo SeedCard(bool writeReferences = true)
    {
        var folder = Path.Combine(_taskStore, TaskStates.AutoReview, CardId);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "task.json"), JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["id"] = CardId,
            ["key"] = CardKey,
            ["title"] = "Concept delivery",
            ["state"] = TaskStates.AutoReview,
            ["mode"] = TaskModes.Concept,
            ["order"] = 1,
        }));
        File.WriteAllText(Path.Combine(folder, "prompt.md"), "Write the delivery Dossier.");
        File.WriteAllText(Path.Combine(folder, "status.md"), "Result: pending.");
        if (writeReferences) AgentStudio.Tasks.ConceptDossierContract.WriteReference(folder, Entrypoint);
        _scanner.InvalidateCache();
        return _scanner.FindJob(CardId, _taskStore)!;
    }

    private static void AddImplementationTask(string descriptorPath)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        var descriptor = JsonSerializer.Deserialize<ConceptWorkbenchDescriptor>(File.ReadAllText(descriptorPath), options)!;
        File.WriteAllText(descriptorPath, JsonSerializer.Serialize(descriptor with
        {
            ImplementationTasks =
            [
                new ConceptImplementationTask
                {
                    Title = "Implement the delivery contract",
                    PromptMarkdown = "Add the approved delivery contract endpoint.",
                },
            ],
        }, options));
    }

    private string Git(params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = _repository,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)} failed: {error}");
        return output.Trim();
    }
}
