using System.Text.Json;
using AgentStudio.Cli;
using AgentStudio.Dispatch;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.ModelRouting;
using AgentStudio.Review;
using AgentStudio.Runner;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

public sealed class CardMoveTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "card-moves-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero));
    private static readonly SelectionRoute From = new("claude", "claude-sonnet-5-5", "medium");
    private static readonly SelectionRoute To = new("codex", "gpt-6.2-sol", "medium");
    private string Watch => Path.Combine(_root, "cards");
    private string TaskPath => Path.Combine(Watch, TaskStates.Ready, "sample", "task.json");
    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    private (CardMoveService Moves, ModelSelectionService Selection, ModelSelectionLedger Ledger,
        TimelineLog Timeline, TaskInfo Card, CardMoveStore Store, AttemptAuthorityService Authority, QuotaService Quota) Fixture(
        string pin = "preference", bool networked = false, double codexUsedPct = 20)
    {
        foreach (var state in TaskStates.All) Directory.CreateDirectory(Path.Combine(Watch, state));
        Directory.CreateDirectory(Path.GetDirectoryName(TaskPath)!);
        File.WriteAllText(TaskPath, JsonSerializer.Serialize(new
        {
            id = "sample", key = "TST-1", title = "Backend card", state = TaskStates.Ready,
            cliType = From.CliType, model = From.Model, thinkingLevel = From.ThinkingLevel, pinMode = pin,
        }));
        var configValues = new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["WatchPaths:0:Name"] = "Move Project",
            ["WatchPaths:0:Path"] = Watch,
            ["WatchPaths:0:RootPath"] = Watch,
        };
        if (networked) configValues["Security:Profile"] = "networked";
        var config = new ConfigurationBuilder().AddInMemoryCollection(configValues).Build();
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
        var card = scanner.FindJob("sample", Watch)!;
        var projects = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        var ledger = new ModelSelectionLedger(config, _clock);
        var adapter = new LoggingModelSelectionLedger(NullLogger<LoggingModelSelectionLedger>.Instance, config, _clock, ledger);
        var policy = new ModelSelectionPolicyStore(config, projects, adapter);
        var cache = new QuotaCacheStore(config, NullLogger<QuotaCacheStore>.Instance);
        cache.Write(networked
            ? [Snapshot("claude", 90) with { SubscriptionKey = "claude-account" },
               Snapshot("codex", codexUsedPct) with { SubscriptionKey = "account-0" }]
            : [Snapshot("claude", 90), Snapshot("codex", codexUsedPct)]);
        var quota = new QuotaService(NullLogger<QuotaService>.Instance,
            [new Probe("claude"), new Probe("codex")], config, cache, clock: _clock);
        var caps = new CliQuotaCapsService(NullLogger<CliQuotaCapsService>.Instance, config);
        var fallback = new CliQuotaFallbackService(config, NullLogger<CliQuotaFallbackService>.Instance, new Catalogue());
        var routing = new ModelRoutingPolicyRegistry();
        var hosts = new V1ReviewExecutorRegistry(_clock);
        hosts.Register("runner", new RegisterRunnerRequest("runner", "host", "instance", "test",
            TaskServerProtocol.Current, [ReviewCapabilities.CodingExecutor]));
        hosts.AdvertiseCapabilities("runner", new CapabilityAdvertisementRequest("runner", "instance", 2, Now, 600, 1,
            [new(CapabilityProtocol.CliExecution("codex"), "cli", "ready"),
             new(CapabilityProtocol.ProviderAuthentication("codex"), "provider-auth", "ready"),
             new(CapabilityProtocol.ModelAcceptance("codex", To.Model!), "model-acceptance", "ready"),
             new(CapabilityProtocol.CodingExecutor, "executor", "ready")]));
        var timeline = new TimelineLog(NullLogger<TimelineLog>.Instance);
        var store = new CardMoveStore(config, new AtomicJsonFileWriter());
        var authority = new AttemptAuthorityService(config, NullLogger<AttemptAuthorityService>.Instance, () => Now);
        var moves = new CardMoveService(store, scanner, timeline, authority, new PickupLockFile(NullLogger<PickupLockFile>.Instance),
            quota, caps, policy, fallback, routing, hosts, new ProviderFitRegistry(NullLogger<ProviderFitRegistry>.Instance),
            new DispatchStore(config),
            new RemoteDispatchRejectionStore(NullLogger<RemoteDispatchRejectionStore>.Instance, scanner), _clock);
        var selection = new ModelSelectionService(quota, caps, fallback,
            new CliQuotaWaitPolicyService(NullLogger<CliQuotaWaitPolicyService>.Instance, config), projects,
            timeProvider: _clock, ledger: adapter, policy: policy, cardMoves: () => moves);
        return (moves, selection, ledger, timeline, card, store, authority, quota);
    }

    private QuotaSnapshot Snapshot(string cli, double used) => new()
    {
        CliType = cli, FetchedAt = Now,
        Windows = [new QuotaWindow { Label = "Weekly", UsedPct = used, ResetAt = Now.AddDays(2) }],
    };

    private CardMoveRequest Request(TaskInfo card) => new("TST-1", card.ProjectName, To.CliType, To.Model!,
        To.ThinkingLevel!, Now.AddHours(1), null, "round", "decision", "Fit");

    [Fact]
    public void CardMove_apply_refuses_hard_pin_with_policy_reason()
    {
        var fixture = Fixture("hard");
        var before = File.ReadAllText(TaskPath);
        var response = fixture.Moves.Apply(Request(fixture.Card), "operator");
        Assert.Null(response.Move);
        Assert.Equal("hard-pin", response.Reason);
        Assert.Equal(before, File.ReadAllText(TaskPath));
        Assert.Empty(fixture.Store.Read());
    }

    [Fact]
    public void CardMove_quota_limit_check_is_not_silently_disabled_by_a_second_fresh_sign_in()
    {
        // A move is approved while one codex sign-in is fresh and under the cap.
        var fixture = Fixture(networked: true, codexUsedPct: 30);
        var move = Assert.IsType<CardMove>(fixture.Moves.Apply(
            Request(fixture.Card) with { EndsAtUsedPct = 50 }, "operator").Move);
        Assert.Single(fixture.Moves.Active());

        // A second, independently fresh sign-in of the same CLI appears and is
        // already past the cap. GetRoutingEvidence can no longer name one account
        // (Snapshot is null because it is ambiguous), but the worst known reading
        // is still known and must still end the move.
        fixture.Quota.IngestHostReading(new HostQuotaReadingDto("codex", new string('b', 64), "host-b", Now,
            "codex 0.150", "Plus", [new HostQuotaWindowDto("Weekly", 95, Now.AddDays(2), null)], null));

        Assert.Empty(fixture.Moves.Active());
        Assert.Equal("quota-limit", fixture.Store.Read().Single(m => m.Id == move.Id).EndReason);
    }

    [Fact]
    public void CardMove_refusal_keeps_normal_admission_and_records_move_id()
    {
        var fixture = Fixture();
        var move = Assert.IsType<CardMove>(fixture.Moves.Apply(Request(fixture.Card), "operator").Move);
        var request = new SelectionRequest
        {
            Consumer = SelectionConsumers.Coding, Project = fixture.Card.ProjectName, TaskKey = "TST-1",
            Pins = new(From.CliType, From.Model, From.ThinkingLevel), IsExplicitPin = true,
        };
        var result = fixture.Selection.Select(new ModelSelectionCall(request, "card-move-test",
            HostAcceptsFallback: (_, _) => false, SnapshotOverride: cli => Snapshot(cli!, 20),
            RecordEveryCall: false)).Result;
        Assert.Equal(From, result.Route);
        Assert.NotEqual("team-distribution", result.Rule);
        Assert.Contains("refused", result.Reason);
        Assert.Equal(move.Id, Assert.Single(fixture.Ledger.Query().Events, entry => entry.DistributionMoveId == move.Id).DistributionMoveId);
    }

    [Theory]
    [InlineData("expiry")]
    [InlineData("undo")]
    [InlineData("owner")]
    [InlineData("claimed")]
    [InlineData("hard")]
    [InlineData("continuation")]
    public void CardMove_selection_and_end_preserve_card_route(string end)
    {
        var fixture = Fixture();
        var before = File.ReadAllText(TaskPath);
        var applied = fixture.Moves.Apply(Request(fixture.Card), "operator");
        Assert.Null(applied.Reason);
        var move = Assert.IsType<CardMove>(applied.Move);
        Assert.Single(fixture.Moves.Active());
        Assert.Equal(before, File.ReadAllText(TaskPath));
        var request = new SelectionRequest
        {
            Consumer = SelectionConsumers.Coding, Project = fixture.Card.ProjectName, TaskKey = "TST-1",
            Pins = new(From.CliType, From.Model, From.ThinkingLevel), IsExplicitPin = true,
        };
        ModelSelectionCall Call(SelectionRequest input) => new(input, "card-move-test",
            SnapshotOverride: cli => Snapshot(cli!, 20));
        var result = fixture.Selection.Select(Call(request)).Result;
        Assert.Equal(To, result.Route);
        Assert.Equal("team-distribution", result.Rule);
        Assert.Equal(move.Id, Assert.Single(fixture.Ledger.Query(rule: "team-distribution").Events).DistributionMoveId);
        switch (end)
        {
            case "expiry": _clock.Advance(TimeSpan.FromHours(1)); break;
            case "undo": Assert.Equal("undone", fixture.Moves.Undo(move.Id, "operator")!.EndReason); break;
            case "owner":
                fixture.Timeline.Append(fixture.Card.FolderPath, TimelineEventKinds.RouteChanged, "human:owner", "Owner route");
                break;
            case "claimed":
                Assert.True(fixture.Authority.AcquireRun(TaskIdentity.AuthorityKey(fixture.Card), "project", null,
                    "runner", "host", 60, "claimed").Accepted);
                break;
            case "hard": request = request with { Pins = request.Pins with { Mode = SelectionPinMode.Hard } }; break;
            case "continuation": request = request with { Continuation = new(From.CliType, From.Model, From.ThinkingLevel) }; break;
        }
        Assert.NotEqual("team-distribution", fixture.Selection.Select(Call(request)).Result.Rule);
        Assert.Equal(before, File.ReadAllText(TaskPath));
        if (end != "continuation")
        {
            Assert.Empty(fixture.Moves.Active());
            var events = fixture.Timeline.ReadAll(fixture.Card.FolderPath).Where(e => e.Kind == TimelineEventKinds.DistributionMove).ToArray();
            Assert.Equal(2, events.Length);
            Assert.All(events, e => Assert.Equal("decision", e.Details!["decisionRecordId"]));
        }
    }

    [Fact]
    public void CardMove_apply_and_undo_drop_only_the_refusal_of_the_route_they_leave()
    {
        var fixture = Fixture();
        var refusals = new RemoteDispatchRejectionStore(NullLogger<RemoteDispatchRejectionStore>.Instance);
        void Refuse(string code, SelectionRoute? route = null) => refusals.Record(fixture.Card, "runner", "host", code,
            "refused", Now, route is null ? null : CapabilityProtocol.ModelAcceptance(route.CliType, route.Model!));
        RemoteDispatchRejection? Stored() => RemoteDispatchRejectionStore.Read(fixture.Card.FolderPath);

        Refuse("host-capability-missing", From);
        var move = Assert.IsType<CardMove>(fixture.Moves.Apply(Request(fixture.Card), "operator").Move);
        Assert.Null(Stored());

        Refuse("host-model-unavailable", To);
        Assert.Single(fixture.Moves.Active());
        Assert.NotNull(Stored());
        fixture.Moves.Undo(move.Id, "operator");
        Assert.Null(Stored());

        Refuse("host-disk-pressure");
        Assert.NotNull(fixture.Moves.Apply(Request(fixture.Card) with { RoundId = "round-2" }, "operator").Move);
        Assert.Equal("host-disk-pressure", Stored()?.Code);
    }

    // The current production catalogue publishes differing thinking levels.
    // This fixture represents a future equal-tier, equal-thinking published pair.
    private sealed class Catalogue : IModelEquivalenceCatalog
    {
        public string Version => "fixture";
        public IReadOnlyList<ModelEquivalenceRoute> Routes =>
            [new(From.CliType, From.Model!, From.ThinkingLevel, To.CliType, To.Model!, To.ThinkingLevel,
                Version, 1, 1, 1, 1, "standard")];
        public bool SameCapabilityClass(string? fromModel, string? toModel) => true;
        public ModelEquivalenceRoute? TryGetRoute(string fromCliType, string? fromModel, string? fromThinkingLevel, string toCliType)
            => Routes.FirstOrDefault(r => r.FromCliType == fromCliType && r.FromModel == fromModel
                && r.FromThinkingLevel == fromThinkingLevel && r.ToCliType == toCliType);
        public (string Model, string? ThinkingLevel)? TryGetEquivalent(string fromCliType, string? fromModel,
            string? fromThinkingLevel, string toCliType) => TryGetRoute(fromCliType, fromModel, fromThinkingLevel, toCliType)
                is { } route ? (route.ToModel, route.ToThinkingLevel) : null;
    }

    private sealed class Probe(string cli) : IQuotaProbe
    {
        public string CliType => cli;
        public Task<QuotaSnapshot> ProbeAsync(CancellationToken ct) => throw new InvalidOperationException("Unexpected quota probe.");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
