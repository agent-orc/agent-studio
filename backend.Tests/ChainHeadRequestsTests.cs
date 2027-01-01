using AgentStudio.Operator;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>AGT-5229: one Needs-you request per escalated or parked chain head that holds Ready cards.</summary>
public sealed class ChainHeadRequestsTests
{
    private static readonly DateTime Now = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
    private const string HostAccess = "AGT-3383 needs host and issuer access before the certificate rotation can run.";
    private const string WorkflowsPermission = "The GitHub App lacks the workflows permission, push refused.";

    [Fact]
    public void A_head_holding_two_ready_cards_for_25_hours_raises_one_request_with_both_keys()
    {
        var head = Escalated("AGT-3383", Now.AddHours(-30), HostAccess) with { Title = "Rotate issuer certificates" };
        var cards = new[] { head, Ready("AGT-3384", Now.AddHours(-25), "AGT-3383"), Ready("AGT-3390", Now.AddHours(-26), "AGT-3383") };

        var fact = Assert.Single(Find(cards));

        Assert.Equal(OperatorDecisionTypes.ChainHeadHolding, fact.Type);
        Assert.Equal("AGT-3383", fact.CardKey);
        Assert.Equal("studio", fact.Project);
        Assert.Equal("Rotate issuer certificates", fact.Title);
        Assert.Equal(["AGT-3384", "AGT-3390"], fact.Cards);
        Assert.Equal(ChainHeadStepCategories.CredentialOrLogin, fact.StepCategory);
        Assert.Equal(Now.AddHours(-26), fact.ObservedAtUtc);
        Assert.Contains(HostAccess, fact.Reason);
        Assert.Contains("holds 2 Ready cards (AGT-3384, AGT-3390) for 26 h", fact.Reason);
        Assert.Contains("category credential-or-login", fact.Reason);
    }

    [Fact]
    public void A_head_holding_ready_cards_for_23_hours_raises_no_request()
    {
        var cards = new[] { Escalated("AGT-3383", Now.AddHours(-30), HostAccess),
            Ready("AGT-3384", Now.AddHours(-23), "AGT-3383"), Ready("AGT-3390", Now.AddHours(-23), "AGT-3383") };

        Assert.Empty(Find(cards));
    }

    [Fact]
    public void The_hold_starts_when_the_head_escalated_after_the_ready_card_entered_ready()
    {
        var cards = new[] { Escalated("AGT-3383", Now.AddHours(-23), HostAccess), Ready("AGT-3384", Now.AddHours(-48), "AGT-3383") };

        Assert.Empty(Find(cards));
    }

    [Fact]
    public void The_request_resolves_after_the_head_moves_to_ready()
    {
        var head = Escalated("AGT-3383", Now.AddHours(-30), HostAccess);
        var waiting = Ready("AGT-3384", Now.AddHours(-25), "AGT-3383");
        var raised = Assert.Single(Find([head, waiting]));
        var moved = head with { State = TaskStates.Ready, ParkedBlocker = null, EnteredLaneAt = Now };

        Assert.Empty(Find([moved, waiting]));
        // The attention list closes the stale occurrence against the live board before the next sweep.
        var board = new OperatorAttentionBoard([moved, waiting], _ => null, _ => null);
        Assert.Empty(OperatorAttention.Project([raised], OperatorDecisionReader.Everything, board: board).Items);
        var open = new OperatorAttentionBoard([head, waiting], _ => null, _ => null);
        var item = Assert.Single(OperatorAttention.Project([raised], OperatorDecisionReader.Everything, board: open).Items);
        Assert.Equal(ChainHeadStepCategories.CredentialOrLogin, item.StepCategory);
        Assert.Equal(["AGT-3384"], item.Cards);
        Assert.False(item.IsDecision);
    }

    [Fact]
    public void The_request_resolves_when_no_ready_card_depends_on_the_head_any_more()
    {
        var head = Escalated("AGT-3383", Now.AddHours(-30), HostAccess);
        Assert.Single(Find([head, Ready("AGT-3384", Now.AddHours(-25), "AGT-3383")]));

        Assert.Empty(Find([head, Ready("AGT-3384", Now.AddHours(-25))]));
        Assert.Empty(Find([head, Ready("AGT-3384", Now.AddHours(-25), "AGT-3383") with { State = TaskStates.Progress }]));
    }

    [Fact]
    public void Two_heads_raise_two_requests()
    {
        var cards = new[]
        {
            Escalated("AGT-3383", Now.AddHours(-30), HostAccess), Ready("AGT-3384", Now.AddHours(-25), "AGT-3383"),
            Escalated("AGT-5052", Now.AddHours(-40), WorkflowsPermission), Ready("AGT-5076", Now.AddHours(-30), "AGT-5052"),
        };

        var facts = Find(cards);

        Assert.Equal(["AGT-3383", "AGT-5052"], facts.Select(fact => fact.CardKey));
        Assert.Equal(["AGT-5076"], facts[1].Cards);
        Assert.Equal(ChainHeadStepCategories.Permission, facts[1].StepCategory);
        Assert.Equal(2, facts.Select(fact => fact.Key).Distinct().Count());
    }

    [Fact]
    public void The_occurrence_key_stays_while_the_held_cards_change_so_the_stream_publishes_once()
    {
        var head = Escalated("AGT-3383", Now.AddHours(-30), HostAccess);
        var first = Assert.Single(Find([head, Ready("AGT-3384", Now.AddHours(-25), "AGT-3383")]));
        var second = Assert.Single(Find([head, Ready("AGT-3384", Now.AddHours(-25), "AGT-3383"),
            Ready("AGT-3390", Now.AddHours(-1), "AGT-3383")], Now.AddHours(1)));

        Assert.Equal(first.Key, second.Key);
        Assert.Equal(["AGT-3384", "AGT-3390"], second.Cards);
        var types = new HashSet<string>([OperatorDecisionTypes.ChainHeadHolding], StringComparer.Ordinal);
        var published = OperatorDecisionPolicy.Diff(new HashSet<string>(StringComparer.Ordinal), [first], types);
        Assert.Single(published.Publish);
        Assert.Empty(OperatorDecisionPolicy.Diff(published.Published, [second], types).Publish);
        Assert.Empty(OperatorDecisionPolicy.Diff(published.Published, [], types).Published);
    }

    [Fact]
    public void A_parked_head_counts_from_its_park_time()
    {
        var parked = Card("AGT-4000", TaskStates.HumanReview, Now.AddHours(-60)) with
        {
            ParkedBlocker = Blocker(Now.AddHours(-30), "Choose between the two store layouts.") with { RequiresDecisionCard = true },
        };

        var fact = Assert.Single(Find([parked, Ready("AGT-4001", Now.AddHours(-48), "AGT-4000")]));

        Assert.Equal(Now.AddHours(-30), fact.ObservedAtUtc);
        Assert.Equal(ChainHeadStepCategories.Decision, fact.StepCategory);
        Assert.Contains("AGT-4000 is parked", fact.Reason);
    }

    [Fact]
    public void An_escalated_head_without_a_recorded_blocker_still_raises_a_request_of_category_other()
    {
        var head = Card("AGT-5000", TaskStates.Escalated, Now.AddHours(-30));

        var fact = Assert.Single(Find([head, Ready("AGT-5001", Now.AddHours(-30), "AGT-5000")]));

        Assert.Equal(ChainHeadStepCategories.Other, fact.StepCategory);
        Assert.Contains("AGT-5000 is escalated: no blocker recorded.", fact.Reason);
    }

    [Fact]
    public void Only_a_direct_dependency_is_a_held_head()
    {
        var cards = new[]
        {
            Escalated("AGT-1", Now.AddHours(-48), HostAccess),
            Card("AGT-2", TaskStates.Preparation, Now.AddHours(-48)) with { References = new() { DependsOn = [new("AGT-1")] } },
            Ready("AGT-3", Now.AddHours(-30), "AGT-2"),
        };

        Assert.Empty(Find(cards));
    }

    [Theory]
    [InlineData(HostAccess, ChainHeadStepCategories.CredentialOrLogin)]
    [InlineData(WorkflowsPermission, ChainHeadStepCategories.Permission)]
    [InlineData("The Codex login expired on the runner host.", ChainHeadStepCategories.CredentialOrLogin)]
    [InlineData("The owner must decide which provider to keep.", ChainHeadStepCategories.Decision)]
    [InlineData("Needs the November billing export as CSV.", ChainHeadStepCategories.ExportOrData)]
    [InlineData("The build host is offline.", ChainHeadStepCategories.Other)]
    [InlineData(null, ChainHeadStepCategories.Other)]
    public void The_step_category_follows_the_blocker_text(string? blocker, string category)
        => Assert.Equal(category, ChainHeadStepCategories.Classify(blocker));

    [Fact]
    public void A_decision_park_without_matching_words_is_a_decision()
        => Assert.Equal(ChainHeadStepCategories.Decision, ChainHeadStepCategories.Classify("Layout A or layout B.", decisionPark: true));

    [Fact]
    public void The_coding_capacity_fact_source_raises_the_request_from_the_published_board()
    {
        var root = Path.Combine(Path.GetTempPath(), "chain-head-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var clock = new FakeTimeProvider(new DateTimeOffset(Now));
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TaskRepository"] = root,
                ["WatchPaths:0:Name"] = "studio",
                ["WatchPaths:0:Path"] = root,
            }).Build();
            var cards = new List<TaskInfo>
            {
                Escalated("AGT-5052", Now.AddHours(-40), WorkflowsPermission) with { WatchPath = root },
                Ready("AGT-5076", Now.AddHours(-30), "AGT-5052") with { WatchPath = root },
            };
            var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
                new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
            var cache = new TaskIndexCache(scanner, NullLogger<TaskIndexCache>.Instance, config, () => cards, timeProvider: clock);
            scanner.SetIndexCache(cache);
            cache.GetSnapshot();
            var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
            var quota = new QuotaService(NullLogger<QuotaService>.Instance, [], config,
                new QuotaCacheStore(config, NullLogger<QuotaCacheStore>.Instance), clock: clock);
            var selection = new ModelSelectionService(quota,
                new CliQuotaCapsService(NullLogger<CliQuotaCapsService>.Instance, config),
                new CliQuotaFallbackService(config, NullLogger<CliQuotaFallbackService>.Instance),
                new CliQuotaWaitPolicyService(NullLogger<CliQuotaWaitPolicyService>.Instance, config), settings, timeProvider: clock);
            var clients = new ClientIdentityStore(config, NullLogger<ClientIdentityStore>.Instance);
            clients.EnsureLoaded();
            var service = new CodingCapacityService(scanner, settings, clients, new V1ReviewExecutorRegistry(clock),
                quota, selection, new OverlapDispatchGuard(clock, NullLogger<OverlapDispatchGuard>.Instance,
                    new OverlapPredictionLedger(Path.Combine(root, "overlap"))),
                new CapacityIdleTracker(), new TaskListGitProjectionCache());

            Assert.Contains(OperatorDecisionTypes.ChainHeadHolding, service.Types);
            var fact = Assert.Single(service.Collect(Now)!, item => item.Type == OperatorDecisionTypes.ChainHeadHolding);

            Assert.Equal("AGT-5052", fact.CardKey);
            Assert.Equal(["AGT-5076"], fact.Cards);
            Assert.Equal(ChainHeadStepCategories.Permission, fact.StepCategory);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static IReadOnlyList<OperatorDecisionFact> Find(IReadOnlyList<TaskInfo> cards, DateTime? now = null)
    {
        var references = TaskReferenceIndex.Build(cards);
        var row = CodingCapacityProjection.Project("studio", cards, references, 2, 0, _ => []);
        return ChainHeadRequests.Find([row], references.Resolve, now ?? Now);
    }

    private static TaskInfo Card(string key, string state, DateTime enteredLaneAt) => new()
    {
        Id = key, Key = key, TaskKey = key, ProjectName = "studio", State = state, EnteredLaneAt = enteredLaneAt,
    };

    private static TaskInfo Ready(string key, DateTime enteredLaneAt, params string[] dependencies)
        => Card(key, TaskStates.Ready, enteredLaneAt) with
        {
            References = new() { DependsOn = dependencies.Select(dependency => new TaskDependencyReference(dependency)).ToList() },
        };

    private static TaskInfo Escalated(string key, DateTime enteredLaneAt, string reason)
        => Card(key, TaskStates.Escalated, enteredLaneAt) with { ParkedBlocker = Blocker(enteredLaneAt, reason) };

    private static ParkedBlockerStatus Blocker(DateTime parkedAt, string reason)
        => new("operator-decision", "manual", "A person resolves the blocker.", parkedAt,
            (long)(Now - parkedAt).TotalSeconds, reason, "blocked", null, "");
}
