using AgentStudio.Pipeline;
using AgentStudio.Runner;
using AgentStudio.Tags;
using AgentStudio.Tasks;
using AgentStudio.Watcher;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5339: full Watcher sweeps. A case blocked by the proposal budget is
/// analysed once, not on every sweep; a case closes when its signal is gone
/// and reopens with a new Problem entry when it returns; a failed probe never
/// closes a case.
/// </summary>
[Trait("Category", "MachineBound")]
public sealed class WatcherSweepLifecycleTests : IDisposable
{
    private const string Project = "Fixture";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "watcher-sweep-lifecycle-" + Guid.NewGuid().ToString("N"));
    private readonly string _watchPath;

    public WatcherSweepLifecycleTests()
    {
        _watchPath = Path.Combine(_root, "project-store");
        foreach (var state in TaskStates.All)
            Directory.CreateDirectory(Path.Combine(_watchPath, state));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public async Task Six_sweeps_over_a_blocked_case_make_one_analysis_call()
    {
        var stack = Build(proposalBudget: 0);
        stack.Probe.Current = [Contradiction()];

        var analysisCalls = 0;
        var blocked = 0;
        for (var sweep = 0; sweep < 5; sweep++)
        {
            var run = await stack.Sweep();
            analysisCalls += run.AnalysisCalls;
            blocked += run.ContingentBlocked;
        }
        Assert.Equal((0, 4), (analysisCalls, blocked));
        Assert.Equal(WatcherCaseStates.Open, Assert.Single(stack.Cases.All(_root)).State);

        // The proposal budget frees up: the case is analysed once and drafted.
        stack.Configuration["Watcher:Contingent:DailyProposalBudget"] = "5";
        stack.Configuration["Watcher:Contingent:WeeklyProposalBudget"] = "5";
        var last = await stack.Sweep();
        analysisCalls += last.AnalysisCalls;

        Assert.Equal(1, analysisCalls);
        Assert.Equal(1, stack.Contingent.GetSnapshot(_root, WatcherContingentBudgets.FromConfiguration(stack.Configuration),
            stack.Clock.GetUtcNow().UtcDateTime).Day.ModelCalls);
        Assert.Equal(1, last.ProposalsCreated);
    }

    [Fact]
    public async Task Case_closes_when_its_signal_is_gone_and_opens_again_when_it_returns()
    {
        var stack = Build(proposalBudget: 0);
        stack.Probe.Current = [Hygiene()];
        await stack.Sweep();

        stack.Probe.Current = [];
        await stack.Sweep();
        var closed = Assert.Single(stack.Cases.All(_root));
        Assert.Equal(WatcherCaseStates.Resolved, closed.State);
        Assert.NotNull(closed.ClearedReason);

        stack.Probe.Current = [Hygiene()];
        await stack.Sweep();
        var reopened = Assert.Single(stack.Cases.All(_root));
        Assert.Equal((WatcherCaseStates.Open, 1), (reopened.State, reopened.SweepCount));

        var feed = new OrchestratorLog(NullLogger<OrchestratorLog>.Instance).Read(_watchPath);
        Assert.Equal(2, feed.Count(x => x.Topic == "watcher-finding-raised"));
        Assert.Single(feed, x => x.Topic == "watcher-case-resolved");
    }

    [Fact]
    public async Task A_failed_probe_closes_no_case()
    {
        var stack = Build(proposalBudget: 0);
        stack.Probe.Current = [Hygiene()];
        await stack.Sweep();

        stack.Probe.Current = [];
        stack.Probe.Fail = true;
        await stack.Sweep();

        Assert.Equal(WatcherCaseStates.Open, Assert.Single(stack.Cases.All(_root)).State);
    }

    [Fact]
    public async Task A_cache_finding_gets_one_draft_card_that_survives_an_api_restart()
    {
        var world = await ApiCacheEffectTests.World.WithFinding();
        var stack = Build(proposalBudget: 10);
        stack.Probe.Collector = (root, now) => new CacheWithoutEffectProbe(world.Monitor, stack.Cases).Collect(root, now);

        var drafted = 0;
        for (var sweep = 0; sweep < 4; sweep++) drafted += (await stack.Sweep()).ProposalsCreated;
        Assert.Equal(1, drafted);
        string[] Drafts() => Directory.GetFiles(_root, "prompt.md", SearchOption.AllDirectories);
        var prompt = File.ReadAllText(Assert.Single(Drafts()));
        foreach (var fact in new[] { "**budget**: 10 bytes", "**requests**: 2000", "**hitRatePercent**: 0",
            "**evictionsPerHour**: 1990", "**onMiss**: the test source" })
            Assert.Contains(fact, prompt);

        // A restarted monitor knows nothing yet. The case keeps its draft for the
        // first hour, and the same finding raised again adds no second card.
        var restarted = new ApiCacheEffectTests.World(budgetEntries: 10);
        world = restarted;
        await restarted.Observe();
        await stack.Sweep();
        Assert.Equal(WatcherCaseStates.DecisionRequired, Assert.Single(stack.Cases.All(_root)).State);
        for (var check = 0; check < 2; check++)
        {
            restarted.ReadInOrder(requests: 1_000);
            await restarted.NextCheck();
        }
        Assert.Single(restarted.Monitor.CacheFindings());
        var again = await stack.Sweep();
        Assert.Equal((0, 0), (again.ProposalsCreated, again.CommentsAppended));
        Assert.Single(Drafts());

        // After a restart with a repaired cache, the case closes once an hour was watched.
        world = new ApiCacheEffectTests.World(budgetEntries: 30);
        await stack.Sweep();
        Assert.Equal(WatcherCaseStates.DecisionRequired, Assert.Single(stack.Cases.All(_root)).State);
        for (var check = 0; check < 12; check++)
        {
            world.ReadInOrder(requests: 1_000);
            await world.NextCheck();
        }
        await stack.Sweep();
        Assert.Equal(WatcherCaseStates.Resolved, Assert.Single(stack.Cases.All(_root)).State);
    }

    private static WatcherSignalObservation Contradiction() => new()
    {
        DetectorClass = WatcherDetectorClasses.Contradiction,
        Project = Project,
        FingerprintKey = "lane-vs-integration:FIX-3",
        Summary = "FIX-3 is in Completed but its delivery is not integrated.",
        AffectedCards = ["FIX-3"],
    };

    private static WatcherSignalObservation Hygiene() => new()
    {
        DetectorClass = WatcherDetectorClasses.Hygiene,
        Project = Project,
        FingerprintKey = "descriptor:FIX-7/task.json",
        Summary = "FIX-7 has an invalid task descriptor.",
    };

    private Stack Build(int proposalBudget)
    {
        var values = new Dictionary<string, string?>
        {
            ["WatchPaths:0:Name"] = Project,
            ["WatchPaths:0:Path"] = _watchPath,
            ["WatchPaths:0:RootPath"] = _watchPath,
            ["TaskRepository"] = _root,
            ["Watcher:Enabled"] = "true",
            ["Watcher:PersistenceSweepsBeforeProposal"] = "2",
            ["Watcher:Contingent:DailyProposalBudget"] = proposalBudget.ToString(),
            ["Watcher:Contingent:WeeklyProposalBudget"] = proposalBudget.ToString(),
            ["Watcher:Contingent:DailyModelCallBudget"] = "100",
            ["Watcher:Contingent:WeeklyModelCallBudget"] = "100",
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var scanner = new TaskScannerService(configuration, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, configuration));
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var mutations = new TaskMutationService(scanner,
            new ClientIdentityStore(configuration, NullLogger<ClientIdentityStore>.Instance),
            new AgentStudio.Registry.ProjectRegistry(configuration, NullLogger<AgentStudio.Registry.ProjectRegistry>.Instance),
            new TaskChangeNotifier(NullLogger<TaskChangeNotifier>.Instance),
            NullLogger<TaskMutationService>.Instance, timeline: timeline);
        var cases = new WatcherCaseStore(NullLogger<WatcherCaseStore>.Instance);
        var contingent = new WatcherContingentService(NullLogger<WatcherContingentService>.Instance);
        var engine = new WatcherCaseEngine(cases, new WatcherSuppressionStore(NullLogger<WatcherSuppressionStore>.Instance));
        var drafting = new WatcherProposalDraftingService(mutations, scanner, timeline,
            new WatcherProposalStore(NullLogger<WatcherProposalStore>.Instance), contingent,
            new TagRegistryService(NullLogger<TagRegistryService>.Instance, configuration), new ModelRoutingPolicyRegistry(),
            NullLogger<WatcherProposalDraftingService>.Instance);
        var analysis = new WatcherAnalysisService(configuration,
            new AgentStudio.Prompts.RuntimePromptService(configuration, NullLogger<AgentStudio.Prompts.RuntimePromptService>.Instance),
            NullLogger<WatcherAnalysisService>.Instance);
        var activity = new WatcherActivityProjector(new OrchestratorLog(NullLogger<OrchestratorLog>.Instance), scanner,
            configuration, NullLogger<WatcherActivityProjector>.Instance);
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-22T08:00:00Z"));
        var probe = new MutableProbe();
        var sweep = new WatcherHostedService([probe], engine, cases, new WatcherEvidencePackBuilder(), analysis, drafting,
            activity, contingent, scanner, configuration, NullLogger<WatcherHostedService>.Instance, clock);
        return new Stack(sweep, probe, cases, contingent, configuration, clock);
    }

    private sealed record Stack(WatcherHostedService Service, MutableProbe Probe, WatcherCaseStore Cases,
        WatcherContingentService Contingent, IConfigurationRoot Configuration, FakeTimeProvider Clock)
    {
        public async Task<WatcherRunSnapshot> Sweep()
        {
            var result = await Service.RunOnceAsync(WatcherOptions.FromConfiguration(Configuration), CancellationToken.None);
            Clock.Advance(TimeSpan.FromMinutes(5));
            return result;
        }
    }

    private sealed class MutableProbe : IWatcherSignalProbe
    {
        public IReadOnlyList<WatcherSignalObservation> Current { get; set; } = [];
        public bool Fail { get; set; }
        public Func<string, DateTime, IReadOnlyList<WatcherSignalObservation>>? Collector { get; set; }
        public string Name => "fixture-mutable";

        public IReadOnlyList<WatcherSignalObservation> Collect(string workspaceRoot, DateTime nowUtc)
            => Fail ? throw new InvalidOperationException("probe failed")
                : Collector is not null ? Collector(workspaceRoot, nowUtc)
                : Current.Select(observation => observation with { ObservedAtUtc = nowUtc }).ToArray();
    }
}
