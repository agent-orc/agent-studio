using AgentStudio.Concept;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the placement date is record data; the concept review never compares it with now.

/// <summary>
/// AGT-5018 (owner decision E3): the local concept review never escalates a concept
/// whose Dossier it read. A review with gaps waits in Human review with its findings on
/// the concept review marker. A concept without a placed Dossier is a real failure and
/// still escalates.
/// </summary>
public sealed class ReviewDecisionOrchestratorConceptReviewTests : IDisposable
{
    private readonly string _workspace;
    private readonly string _watchPath;
    private readonly string _repository;
    private readonly TimelineLog _timeline = new(NullLogger<TimelineLog>.Instance);
    private const string Project = "demo";

    public ReviewDecisionOrchestratorConceptReviewTests()
    {
        _workspace = Path.Combine(Path.GetTempPath(), "rdo-concept-review-" + Guid.NewGuid().ToString("N"));
        _watchPath = Path.Combine(_workspace, "projects", Project);
        _repository = Path.Combine(_workspace, "repository");
        Directory.CreateDirectory(_repository);
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(_watchPath, state));
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspace, recursive: true); } catch { /* best-effort */ }
    }

    [Theory]
    [InlineData("[[TASK_DONE]]")]
    [InlineData("[[TASK_NEEDS_INPUT: Which retention window is the default?]]")]
    public async Task A_concept_review_with_gaps_waits_in_human_review_for_its_concept_review(string sentinel)
    {
        var folder = SeedConcept("export-retention", sentinel, placed: true);
        Directory.CreateDirectory(Path.Combine(_repository, "docs", "export-retention"));

        var result = await BuildOrchestrator().ProcessCardAsync(
            _workspace, Project, "export-retention", _watchPath, CancellationToken.None);

        Assert.Equal("concept", result.Reason);
        var human = Path.Combine(_watchPath, TaskStates.HumanReview, "export-retention");
        Assert.True(Directory.Exists(human), "The concept waits in Human review. Lanes: " + Lanes("export-retention"));
        Assert.False(Directory.Exists(Path.Combine(_watchPath, TaskStates.Escalated, "export-retention")));
        var marker = SteerPendingMarker.TryRead(human);
        Assert.Equal(SteerPendingKinds.ConceptSightReview, marker?.Kind);
        Assert.Contains("workbench.json is missing.", marker?.Question);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public async Task A_concept_without_a_placed_dossier_still_escalates()
    {
        SeedConcept("export-retention", "[[TASK_DONE]]", placed: false);

        await BuildOrchestrator().ProcessCardAsync(
            _workspace, Project, "export-retention", _watchPath, CancellationToken.None);

        var escalated = Path.Combine(_watchPath, TaskStates.Escalated, "export-retention");
        Assert.True(Directory.Exists(escalated), "A missing placement record is a real failure.");
        Assert.Null(SteerPendingMarker.TryRead(escalated));
    }

    private string Lanes(string slug) => string.Join(", ", TaskStates.All
        .Where(state => Directory.Exists(Path.Combine(_watchPath, state, slug))));

    private string SeedConcept(string slug, string sentinel, bool placed)
    {
        var dir = Path.Combine(_watchPath, TaskStates.AutoReview, slug);
        Directory.CreateDirectory(Path.Combine(dir, "logs"));
        File.WriteAllText(Path.Combine(dir, "task.json"),
            $"{{\"id\":\"{slug}\",\"title\":\"{slug} title\",\"state\":\"{TaskStates.AutoReview}\",\"order\":1,\"agent\":\"claude\",\"mode\":\"concept\"}}");
        File.WriteAllText(Path.Combine(dir, "prompt.md"), $"# {slug}\n\nWrite the concept.\n");
        File.WriteAllText(Path.Combine(dir, "logs", "cli-output.log"),
            $"[12:00:00.000] [stdout] starting{Environment.NewLine}" +
            $"[12:00:01.000] [stdout] {sentinel}{Environment.NewLine}");
        if (placed)
            ConceptWorkbenchStore.Write(dir, new ConceptWorkbenchRecord
            {
                RepoRelativeDirectory = $"docs/{slug}",
                RepoRelativeEntrypoint = $"docs/{slug}/index.html",
                Title = slug,
                PublishedAt = new DateTime(2026, 12, 13, 9, 0, 0, DateTimeKind.Utc),
            });
        return dir;
    }

    private ReviewDecisionOrchestrator BuildOrchestrator()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = _workspace,
                ["WatchPaths:0:Name"] = Project,
                ["WatchPaths:0:Path"] = _watchPath,
                ["WatchPaths:0:RootPath"] = _watchPath,
                ["WatchPaths:0:RepositoryPath"] = _repository,
                ["ReviewDecisionOrchestrator:Enabled"] = "true",
                ["ReviewDecisionOrchestrator:CallsPerHour"] = "100"
            })
            .Build();
        var summary = new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config);
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance, summary);
        var stateMachine = new TaskStateMachine(scanner, NullLogger<TaskStateMachine>.Instance);
        var chatLog = new OrchestratorChatLog(NullLogger<OrchestratorChatLog>.Instance);
        var prompts = new RuntimePromptService(config, NullLogger<RuntimePromptService>.Instance);
        var aspectRunner = new AspectRunnerService(prompts, NullLogger<AspectRunnerService>.Instance);
        var statusSnapshot = new AutoReviewStatusSnapshot();
        var indexCache = new TaskIndexCache(scanner, NullLogger<TaskIndexCache>.Instance, config);
        scanner.SetIndexCache(indexCache);
        var mutations = new TaskMutationService(scanner, new ClientIdentityStore(config, NullLogger<ClientIdentityStore>.Instance), new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance), new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance), NullLogger<TaskMutationService>.Instance);
        var git = new GitService(NullLogger<GitService>.Instance, scanner, config);
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        var transitions = new TaskTransitionService(scanner, stateMachine, mutations, git, settings, NullLogger<TaskTransitionService>.Instance);
        var taskAccess = new AgentStudio.TaskAccess.TaskAccessService(
            scanner, mutations, stateMachine, transitions, indexCache,
            NullLogger<AgentStudio.TaskAccess.TaskAccessService>.Instance);
        var orchestrator = new ReviewDecisionOrchestrator(
            scanner, stateMachine, taskAccess, chatLog, prompts, aspectRunner, statusSnapshot, config,
            NullLogger<ReviewDecisionOrchestrator>.Instance,
            timeline: _timeline);
        orchestrator.CliRunner = (_, _) => Task.FromResult("[[ORCHESTRATOR_DECISION: action=escalate; reason=unused]]");
        return orchestrator;
    }
}
