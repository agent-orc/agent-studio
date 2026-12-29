using AgentStudio.Cli;
using AgentStudio.DecisionRecords;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.Operator;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Runner;
using AgentStudio.Shared;
using AgentStudio.Tasks;
using AgentStudio.TaskServer.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5246, QD-D1 option C, QD-D6 option B and QD-D8 option B: a distribution round evaluates the
/// distribution rules, writes one decision record and, in rules mode, applies the default plan through
/// the appliers. The 15 December 2026 fixture: at 10:00Z the Claude weekly window stands at 95 % with
/// its reset at 12:00Z and the Codex weekly window at 12 %.
/// </summary>
public sealed class DistributionRoundTests : IDisposable
{
    private const string Project = "Tail Project";
    private const string Step = "aspect-code-quality";
    private const string Type = "task";
    private static readonly DateTime Start = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Reset = new(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
    private static readonly string Account = ProviderAccountDigest.Create("claude", "round-fixture");
    private static readonly string CodexAccount = ProviderAccountDigest.Create("codex", "round-fixture");
    private static readonly SelectionRoute ClaudeReview = new("claude", "claude-opus-5-5", "high");
    private static readonly SelectionRoute CodexReview = new("codex", "gpt-6-sol", "medium");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "distribution-rounds-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(Start));
    private string Watch => Path.Combine(_root, "cards");
    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    private sealed record Fixture(DistributionRoundService Rounds, ModelSelectionPolicyStore Policy, CardMoveStore Store,
        StudioDecisionStore Decisions, Inputs Inputs, RecordingApplier Applier);

    private IConfiguration Config()
    {
        foreach (var state in TaskStates.All) Directory.CreateDirectory(Path.Combine(Watch, state));
        return new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["WatchPaths:0:Name"] = Project,
            ["WatchPaths:0:Path"] = Watch,
            ["WatchPaths:0:RootPath"] = Watch,
        }).Build();
    }

    private static ModelSelectionPolicyStore PolicyStore(IConfiguration config, ProjectSettingsService projects, TimeProvider clock)
    {
        var ledger = new ModelSelectionLedger(config, clock);
        return new ModelSelectionPolicyStore(config, projects,
            new LoggingModelSelectionLedger(NullLogger<LoggingModelSelectionLedger>.Instance, config, clock, ledger));
    }

    private static StudioDecisionStore DecisionStore(IConfiguration config) =>
        new(config, new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance));

    /// <summary>A round service over a fixed set of facts and an applier that records its calls.</summary>
    private Fixture Backend(DistributionFacts? facts = null, string? mode = null)
    {
        var config = Config();
        var projects = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        var policy = PolicyStore(config, projects, _clock);
        if (mode is not null) policy.SetQuotaDistributionMode(mode);
        var store = new CardMoveStore(config, new AtomicJsonFileWriter());
        var decisions = DecisionStore(config);
        var inputs = new Inputs(() => facts ?? December(Now));
        var applier = new RecordingApplier();
        return new(new DistributionRoundService(store, policy, inputs, applier, decisions, _clock,
            NullLogger<DistributionRoundService>.Instance), policy, store, decisions, inputs, applier);
    }

    private static DistributionRoute Route(SelectionRoute route, string? account) => new(route, account, 2, 2, "standard", 1);

    private static DistributionRoute Card(string provider) =>
        Route(new(provider, provider == "claude" ? "claude-sonnet-5-5" : "gpt-6.2-sol", "medium"),
            provider == "claude" ? Account : CodexAccount);

    private static QuotaOutlookWindow Window(string provider, string label, double used, DateTime reset, double? projected,
        double? median, DateTime now) =>
        new(provider, provider == "claude" ? Account : CodexAccount, label, used, reset, (reset - now).TotalHours, 95, 85,
            95 - used, projected, null, null, "fresh", median);

    private static DistributionCard ReadyCard(string key, string stored, string fit, int age, params string[] targets) =>
        new(key, TaskStates.Ready, false, Card(stored), SelectionPinMode.Preference, null,
            new(key, fit, [], "fixture", []), targets.Select(target => new DistributionEquivalent(Card(target), true)).ToArray(),
            Start.AddHours(-age));

    private static DistributionReviewStep ReviewStep(string step) =>
        new(Project, Type, step, Route(CodexReview, CodexAccount), SelectionPinMode.Preference,
            [new DistributionEquivalent(Route(ClaudeReview, Account), true)]);

    /// <summary>
    /// The 15 December fixture. Claude has 3 points of headroom to its tail ceiling and 0.6 points per
    /// card, so its move limit is 5: three fitting Ready cards and two of the three review steps move.
    /// </summary>
    private static DistributionFacts December(DateTime now) => new(
        [Window("claude", "Weekly", 95, Reset, 95, 0.6, now), Window("claude", "5h", 20, Start.AddHours(3), 30, null, now),
         Window("codex", "Weekly", 12, Start.AddHours(134), 20, null, now)],
        [ReadyCard("TST-1", "codex", "claude", 4, "claude"), ReadyCard("TST-2", "codex", "claude", 3, "claude"),
         ReadyCard("TST-3", "codex", "claude", 2, "claude"), ReadyCard("TST-4", "codex", "codex", 1, "claude")],
        [ReviewStep(Step), ReviewStep("aspect-security"), ReviewStep("aspect-tests")], [], new(CardMoveService.MaxMoves), now);

    private static DistributionFacts CodexOnly(DateTime now) => December(now) with
    {
        Windows = [Window("codex", "Weekly", 12, Start.AddHours(134), 20, null, now)],
    };

    [Fact]
    public void DistributionRound_setting_defaults_to_off_on_an_existing_workspace()
    {
        var config = Config();
        var projects = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        // A workspace policy written before AGT-5246 carries no quotaDistribution entry.
        File.WriteAllText(Path.Combine(_root, "model-selection-policy.json"), """{ "version": 1, "revision": 7, "shortStepReservePoints": 12 }""");

        var existing = PolicyStore(config, projects, _clock).Get();
        Assert.Equal(QuotaDistributionModes.Off, existing.QuotaDistribution.Mode);
        Assert.Equal(QuotaDistributionModes.Off, QuotaDistributionSetting.Of(existing));
        Assert.Equal(12, existing.ShortStepReservePoints);

        var updated = PolicyStore(config, projects, _clock).SetQuotaDistributionMode(QuotaDistributionModes.Shadow);
        Assert.Equal(8, updated.Revision);
        var reloaded = PolicyStore(config, projects, _clock).Get();
        Assert.Equal(QuotaDistributionModes.Shadow, QuotaDistributionSetting.Of(reloaded));
        Assert.Equal(12, reloaded.ShortStepReservePoints);
        Assert.Throws<ArgumentException>(() => PolicyStore(config, projects, _clock).SetQuotaDistributionMode("auto"));
        Assert.Equal(QuotaDistributionModes.Off, QuotaDistributionSetting.Of(new ModelSelectionPolicy { QuotaDistribution = new("auto") }));
    }

    [Fact]
    public void DistributionRound_off_records_nothing()
    {
        var fixture = Backend();

        Assert.Null(fixture.Rounds.Run(DistributionRoundService.ScheduleTrigger));
        Assert.Null(fixture.Rounds.Tick());

        Assert.Empty(fixture.Store.ReadRounds());
        Assert.Equal(0, fixture.Inputs.Collected);
        Assert.Empty(fixture.Applier.Applied);
        Assert.Null(fixture.Decisions.FindId(StudioDecisionWriter.Source("quota-distribution-round", "any")));
    }

    [Fact]
    public void DistributionRound_shadow_records_without_applying()
    {
        var fixture = Backend(mode: QuotaDistributionModes.Shadow);

        var round = Assert.IsType<DistributionRound>(fixture.Rounds.Run(DistributionRoundService.ScheduleTrigger));

        Assert.Equal(DistributionRoundStatus.Recorded, round.Status);
        Assert.False(round.Applies);
        Assert.False(round.Applied);
        Assert.Empty(fixture.Applier.Applied);
        Assert.NotEmpty(round.ChosenMoves);
        Assert.All(round.ChosenMoves, move => Assert.Null(move.Result));
        var record = Assert.IsType<StudioDecisionRecord>(fixture.Decisions.Read(round.DecisionRecordId!));
        var step = Assert.Single(record.Timeline);
        Assert.Equal("distribution-round", step.Kind);
        Assert.Equal(StudioDecisionStatuses.Decided, step.Status);
        Assert.True(Assert.Single(step.Deciders).Shadow);
        var recorded = Assert.IsType<DistributionRound>(step.DistributionRound);
        Assert.False(recorded.Applied);
        Assert.Equal(QuotaDistributionModes.Shadow, recorded.Mode);
        Assert.Equal(QuotaDistributionRoundPolicy.RuleRevision, recorded.RuleRevision);
        Assert.Equal(3, recorded.Readings.Count);
        Assert.Contains(recorded.Windows, window => window.CliType == "claude" && window.WindowLabel == "Weekly"
            && window.State == "use-before-reset" && window.MoveLimit == 5);
        Assert.Contains(recorded.RefusedCandidates, refusal => refusal.Kind == "step-move" && refusal.Reason == "target-not-open");
        Assert.Equal(recorded.ChosenMoves.Select(move => move.Action), recorded.AllowedMoves);
        Assert.Equal(new[] { "TST-1", "TST-2", "TST-3" }, record.Places.CardKeys.Order());
        Assert.Equal("round-not-applied", fixture.Rounds.Undo(round.Id, "operator").Error);
    }

    [Fact]
    public void DistributionRound_rules_applies_the_default_plan_with_the_record_id()
    {
        var fixture = Backend(mode: QuotaDistributionModes.Rules);

        var round = Assert.IsType<DistributionRound>(fixture.Rounds.Run(DistributionRoundService.ScheduleTrigger));

        Assert.Equal(DistributionRoundStatus.Applied, round.Status);
        Assert.True(round.Applied);
        Assert.Equal(round.ChosenMoves.Select(move => move.Action),
            QuotaDistributionPolicy.Decide(December(Start)).DefaultPlan);
        Assert.Equal(round.ChosenMoves.Count, fixture.Applier.Applied.Count);
        Assert.All(fixture.Applier.Applied, call =>
        {
            Assert.Equal(round.Id, call.RoundId);
            Assert.Equal(round.DecisionRecordId, call.RecordId);
        });
        Assert.All(round.ChosenMoves, move => Assert.True(move.IsApplied));
        Assert.Equal(new[] { Project }, round.ChosenMoves.Select(move => move.Project).Distinct());
        var record = Assert.IsType<StudioDecisionRecord>(fixture.Decisions.Read(round.DecisionRecordId!));
        Assert.Equal(new[] { "distribution-round", "distribution-round-applied" }, record.Timeline.Select(step => step.Kind));
        Assert.Equal(StudioDecisionStatuses.Open, record.Timeline[0].Status);
        Assert.False(record.Timeline[0].DistributionRound!.Applied);
        Assert.True(record.Timeline[1].DistributionRound!.Applied);
        Assert.Equal(StudioDecisionStatuses.Decided, record.Status);
    }

    [Fact]
    public void DistributionRound_single_provider_skips_without_a_record()
    {
        var fixture = Backend(CodexOnly(Start), QuotaDistributionModes.Rules);

        var skipped = Assert.IsType<DistributionRound>(fixture.Rounds.Run(DistributionRoundService.ScheduleTrigger));
        _clock.Advance(TimeSpan.FromMinutes(15));
        var again = Assert.IsType<DistributionRound>(fixture.Rounds.Run(DistributionRoundService.ScheduleTrigger));

        Assert.Equal(DistributionRoundStatus.Skipped, skipped.Status);
        Assert.Equal(QuotaDistributionRoundPolicy.SingleProvider, skipped.SkipReason);
        Assert.Null(skipped.DecisionRecordId);
        Assert.Empty(skipped.ChosenMoves);
        Assert.Equal(skipped.Id, again.Id);
        Assert.Equal(1, again.Repeats);
        Assert.Single(fixture.Store.ReadRounds());
        Assert.Empty(fixture.Applier.Applied);
        Assert.Null(fixture.Decisions.FindId(StudioDecisionWriter.Source("quota-distribution-round", skipped.Id)));
        Assert.Equal((0, 0), (fixture.Rounds.DispatchTerms(Project, _clock.GetUtcNow()).Hints.Count,
            fixture.Rounds.DispatchTerms(Project, _clock.GetUtcNow()).Holds.Count));
    }

    /// <summary>
    /// AGT-5553: Claude at 80 percent and Codex at 14 percent of their weekly windows, read through the outlook.
    /// </summary>
    private static DistributionFacts EarlyCodex(Func<QuotaSnapshot, QuotaSnapshot> codex)
    {
        QuotaSnapshot Reading(string provider, string account, double used, double elapsed)
        {
            var start = Start - elapsed * TimeSpan.FromDays(7);
            return new()
            {
                CliType = provider, SubscriptionKey = account, FetchedAt = Start.AddMinutes(-3),
                Windows = [new QuotaWindow { Label = "Weekly", UsedPct = used, ObservedStartAt = start, ResetAt = start.AddDays(7) }],
            };
        }
        var windows = QuotaOutlook.Compute([Reading("claude", Account, 60, 0.80), codex(Reading("codex", CodexAccount, 9, 0.14))],
            new Caps(), 10, Start, TimeSpan.FromMinutes(10));
        return new(windows, [ReadyCard("TST-1", "claude", "codex", 1, "codex")], [], [], new(CardMoveService.MaxMoves), Start);
    }

    private sealed class Caps : IQuotaCapTable
    {
        public int GetCap(string cliType, string windowLabel) => QuotaCapDefaults.CapPct;
    }

    [Fact]
    public void DistributionRound_runs_while_one_provider_window_is_too_young_for_a_projection()
    {
        var fixture = Backend(EarlyCodex(codex => codex), QuotaDistributionModes.Shadow);

        var round = Assert.IsType<DistributionRound>(fixture.Rounds.Run(DistributionRoundService.ScheduleTrigger));

        Assert.NotEqual(DistributionRoundStatus.Skipped, round.Status);
        Assert.Null(round.SkipReason);
        Assert.NotNull(round.DecisionRecordId);
        Assert.Equal(["normal", "normal"], round.Windows.Select(window => window.State));
        var move = Assert.Single(round.ChosenMoves);
        Assert.Equal(("card-move", "TST-1", "fit-match"), (move.Action.Kind, move.Action.Subject, move.Action.Reason));
        Assert.Empty(fixture.Applier.Applied);
    }

    [Theory]
    [InlineData("moved-reset")]
    [InlineData("unconfirmed-drop")]
    public void DistributionRound_skips_when_the_second_reading_is_not_confirmed(string conflict)
    {
        var facts = EarlyCodex(codex => conflict == "moved-reset"
            ? codex with { Windows = [codex.Windows[0] with { ResetAt = codex.Windows[0].ResetAt!.Value.AddHours(5) }] }
            : codex with { Suspicious = true });
        Assert.Equal("suspicious", facts.Windows[1].Evidence);

        var round = Assert.IsType<DistributionRound>(Backend(facts, QuotaDistributionModes.Shadow)
            .Rounds.Run(DistributionRoundService.ScheduleTrigger));

        Assert.Equal(DistributionRoundStatus.Skipped, round.Status);
        Assert.Equal(QuotaDistributionRoundPolicy.SingleProvider, round.SkipReason);
    }

    [Fact]
    public void DistributionRound_replays_15_December_in_rules_mode_with_every_move_ending_at_the_reset()
    {
        var fixture = Backend(mode: QuotaDistributionModes.Rules);

        var round = Assert.IsType<DistributionRound>(fixture.Rounds.Tick());

        Assert.Equal(QuotaDistributionRoundPolicy.ResetHeadroom, round.Trigger);
        Assert.Single(fixture.Store.ReadRounds());
        var allowance = Assert.Single(round.ChosenMoves, move => move.Action.Kind == "allowance");
        Assert.Equal(98, allowance.Action.Ceiling);
        Assert.Equal("claude", allowance.Action.Window.CliType);
        Assert.Equal(Account, allowance.Action.Window.SubscriptionKey);
        Assert.Equal(Project, allowance.Project);
        var cards = round.ChosenMoves.Where(move => move.Action.Kind == "card-move").ToArray();
        Assert.Equal(new[] { "TST-1", "TST-2", "TST-3" }, cards.Select(move => move.Action.Subject));
        Assert.All(cards, move => Assert.Equal("claude", move.Action.Target!.Route.CliType));
        var steps = round.ChosenMoves.Where(move => move.Action.Kind == "step-move").ToArray();
        Assert.Equal(new[] { "aspect-code-quality", "aspect-security" }, steps.Select(move => move.Action.StepId));
        Assert.Equal(round.Windows.Single(window => window.CliType == "claude" && window.WindowLabel == "Weekly").MoveLimit,
            cards.Length + steps.Length);
        Assert.Contains(round.RefusedCandidates, refusal => refusal.StepId == "aspect-tests" && refusal.Reason == "target-not-open");
        Assert.DoesNotContain(round.ChosenMoves, move => move.Action.Subject == "TST-4");
        Assert.All(round.ChosenMoves, move => Assert.Equal(Reset, move.Action.Until));
        Assert.All(round.ChosenMoves, move => Assert.True(move.IsApplied));

        // One round per window state change: the next ticks inside the quarter hour run nothing.
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Null(fixture.Rounds.Tick());
        _clock.Advance(TimeSpan.FromMinutes(14));
        Assert.Equal(DistributionRoundService.ScheduleTrigger, Assert.IsType<DistributionRound>(fixture.Rounds.Tick()).Trigger);
    }

    [Fact]
    public void DistributionRound_undo_by_the_Owner_undoes_every_move_and_appends_an_owner_override()
    {
        var fixture = Backend(mode: QuotaDistributionModes.Rules);
        var round = Assert.IsType<DistributionRound>(fixture.Rounds.Run(DistributionRoundService.ScheduleTrigger));
        fixture.Applier.FailUndo = round.ChosenMoves.First(move => move.Action.Kind == "step-move").MoveId;

        var partial = fixture.Rounds.Undo(round.Id, "human:owner-1", "owner-1");
        Assert.Equal("round-undo-incomplete", partial.Error);
        Assert.Equal(DistributionRoundStatus.Applied, partial.Round!.Status);
        Assert.Single(fixture.Decisions.Read(round.DecisionRecordId!)!.Timeline.Skip(1));

        fixture.Applier.FailUndo = null;
        var undone = fixture.Rounds.Undo(round.Id, "human:owner-1", "owner-1");
        Assert.Null(undone.Error);
        Assert.Equal(DistributionRoundStatus.Undone, undone.Round!.Status);
        Assert.Equal(round.ChosenMoves.Select(move => move.MoveId).Order(),
            fixture.Applier.Undone.Distinct().Order());
        Assert.All(undone.Round.ChosenMoves, move => Assert.Equal("undone", move.Undo));
        var record = Assert.IsType<StudioDecisionRecord>(fixture.Decisions.Read(round.DecisionRecordId!));
        var last = record.Timeline[^1];
        Assert.Equal("owner-override", last.Kind);
        Assert.Equal("undo", last.Choice);
        Assert.Equal("human:owner-1", Assert.Single(last.Deciders).Identity);
        Assert.Equal(StudioDecisionStatuses.Overridden, record.Status);

        var calls = fixture.Applier.Undone.Count;
        var repeated = fixture.Rounds.Undo(round.Id, "human:owner-1", "owner-1");
        Assert.Equal(((string?)null, DistributionRoundStatus.Undone), (repeated.Error, repeated.Round!.Status));
        Assert.Equal(calls, fixture.Applier.Undone.Count);
        Assert.Equal(3, fixture.Decisions.Read(round.DecisionRecordId!)!.Timeline.Count);
        Assert.Equal("round-not-found", fixture.Rounds.Undo("20261215T100000Z-unknown", "operator").Error);
    }

    [Fact]
    public void DistributionRound_undo_restores_the_step_route_and_the_cap_through_the_real_appliers()
    {
        var config = Config();
        var scanner = new TaskScannerService(config, NullLogger<TaskScannerService>.Instance,
            new SummaryGenerationService(NullLogger<SummaryGenerationService>.Instance, config));
        var settings = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        settings.SetPipelineStep(Project, Type, Step, new PipelineStepSetting
        {
            Enabled = true, CliType = CodexReview.CliType, Model = CodexReview.Model, ThinkingLevel = CodexReview.ThinkingLevel,
            PinMode = "preference",
        }, synchronizeModelRoute: true);
        var policy = PolicyStore(config, settings, _clock);
        policy.SetQuotaDistributionMode(QuotaDistributionModes.Rules);
        var store = new CardMoveStore(config, new AtomicJsonFileWriter());
        var feed = new DistributionFeed(scanner, new OrchestratorLog(NullLogger<OrchestratorLog>.Instance, config));
        var adapter = new QuotaChangeAdapter(policy, new Evidence(() => new QuotaReport
        {
            At = Now, TtlSeconds = 600, Snapshots = [Claude(), Codex()],
        }), new ModelSelectionLedger(config, _clock), _clock);
        var steps = new StepMoveService(store, settings, new StepRouteWriter(settings, _ => { }), feed, _clock, config,
            NullLogger<StepMoveService>.Instance);
        var allowances = new ResetTailAllowanceService(store, adapter, policy, feed, _clock,
            NullLogger<ResetTailAllowanceService>.Instance);
        var decisions = DecisionStore(config);
        var facts = December(Start) with { Cards = [], ReviewSteps = [ReviewStep(Step)] };
        // Card moves have their own applier tests (AGT-5243); this round holds an allowance and a step move.
        var rounds = new DistributionRoundService(store, policy, new Inputs(() => facts),
            new DistributionMoveApplier(null!, steps, allowances), decisions, _clock, NullLogger<DistributionRoundService>.Instance);

        var round = Assert.IsType<DistributionRound>(rounds.Run(DistributionRoundService.ScheduleTrigger));
        Assert.Equal(new[] { "allowance", "step-move" }, round.ChosenMoves.Select(move => move.Action.Kind).Order());
        Assert.All(round.ChosenMoves, move => Assert.True(move.IsApplied, move.Result));
        Assert.Equal(98, policy.Get().CapFor("claude", "Weekly", Account, Reset));
        Assert.Equal("claude", settings.PreviewStepRoute(Project, Type, Step).Setting?.CliType);
        var stepMove = Assert.Single(store.ReadStepMoves());
        Assert.Equal(round.Id, stepMove.RoundId);
        Assert.Equal(round.DecisionRecordId, stepMove.DecisionRecordId);
        Assert.Equal(round.DecisionRecordId, Assert.Single(store.ReadAllowances()).DecisionRecordId);

        _clock.Advance(TimeSpan.FromMinutes(30));
        var undone = rounds.Undo(round.Id, "human:owner-1", "owner-1");

        Assert.Null(undone.Error);
        Assert.Equal(95, policy.Get().CapFor("claude", "Weekly", Account, Reset));
        Assert.Equal("codex", settings.PreviewStepRoute(Project, Type, Step).Setting?.CliType);
        Assert.Equal(DistributionMoveStatus.Restored, Assert.Single(store.ReadStepMoves()).Status);
        var allowance = Assert.Single(store.ReadAllowances());
        Assert.Equal((DistributionMoveStatus.Restored, "undone"), (allowance.Status, allowance.EndReason));
        Assert.Empty(adapter.RestoreRequests());
        Assert.Equal("owner-override", decisions.Read(round.DecisionRecordId!)!.Timeline[^1].Kind);
    }

    [Fact]
    public void DistributionRound_order_hints_and_holds_of_an_applied_round_reach_the_dispatch_facts()
    {
        // Claude is in its reset tail; Codex is near its limit and resets within 24 hours.
        var facts = new DistributionFacts(
            [Window("claude", "Weekly", 95, Reset, 95, 1, Start), Window("claude", "5h", 20, Start.AddHours(3), 30, null, Start),
             Window("codex", "Weekly", 82, Start.AddHours(20), 84, null, Start)],
            [ReadyCard("ORD-1", "claude", "claude", 3), ReadyCard("ORD-2", "claude", "claude", 2),
             ReadyCard("ORD-3", "claude", "claude", 1), ReadyCard("HLD-1", "codex", "codex", 4)],
            [], [], new(CardMoveService.MaxMoves), Start);
        var fixture = Backend(facts, QuotaDistributionModes.Rules);

        var round = Assert.IsType<DistributionRound>(fixture.Rounds.Run(DistributionRoundService.ScheduleTrigger));
        var (hints, holds) = fixture.Rounds.DispatchTerms(Project, _clock.GetUtcNow());

        Assert.Equal(new[] { "ORD-1", "ORD-2", "ORD-3" }, hints.Select(hint => hint.CardKey));
        Assert.All(hints, hint => Assert.Equal(new DateTimeOffset(Reset), hint.Until));
        var hold = Assert.Single(holds);
        Assert.Equal(("HLD-1", round.Id), (hold.CardKey, hold.RoundId));
        Assert.Equal(new DateTimeOffset(Start.AddHours(20)), hold.WaitsFor);
        Assert.Empty(fixture.Rounds.DispatchTerms("Other Project", _clock.GetUtcNow()).Hints);

        var ready = new[] { "HLD-1", "ORD-3", "ORD-2", "ORD-1", "FREE-1" }
            .Select((key, index) => new DispatchReadyCard(key, DispatchReadyCard.UnpinnedOrder, _clock.GetUtcNow().AddMinutes(-index),
                [], true, DispatchForecast.Unknown, [])).ToArray();
        var plan = MonolithTransitionAdapter.DispatchPlan(new DispatchFacts(Project, _clock.GetUtcNow(), ready, [], 1,
                DispatchLedgerSummary.Empty, [], QuotaOrderHints: hints, QuotaHolds: holds),
            DispatchStrategies.Starter(DispatchStrategies.LaneEntry));
        Assert.Equal(new[] { "ORD-1", "ORD-2", "ORD-3" }, plan.Order.Take(3).Select(entry => entry.CardKey).Order());
        Assert.Contains(plan.Holds, held => held.CardKey == "HLD-1" && held.ReasonCode == DispatchReasonCodes.QuotaNearLimit);
        Assert.DoesNotContain("HLD-1", plan.Admitted);

        // A later shadow round fills nothing, and neither does an undone round.
        fixture.Policy.SetQuotaDistributionMode(QuotaDistributionModes.Shadow);
        _clock.Advance(TimeSpan.FromMinutes(15));
        Assert.Equal(DistributionRoundStatus.Recorded, fixture.Rounds.Run(DistributionRoundService.ScheduleTrigger)!.Status);
        Assert.Equal((0, 0), Count(fixture.Rounds.DispatchTerms(Project, _clock.GetUtcNow())));

        fixture.Policy.SetQuotaDistributionMode(QuotaDistributionModes.Rules);
        _clock.Advance(TimeSpan.FromMinutes(15));
        var applied = fixture.Rounds.Run(DistributionRoundService.ScheduleTrigger)!;
        Assert.Equal((3, 1), Count(fixture.Rounds.DispatchTerms(Project, _clock.GetUtcNow())));
        Assert.Null(fixture.Rounds.Undo(applied.Id, "operator").Error);
        Assert.Equal((0, 0), Count(fixture.Rounds.DispatchTerms(Project, _clock.GetUtcNow())));
        Assert.Equal("distribution-round-undone", fixture.Decisions.Read(applied.DecisionRecordId!)!.Timeline[^1].Kind);
    }

    private static (int, int) Count((IReadOnlyList<QuotaOrderHint> Hints, IReadOnlyList<QuotaHold> Holds) terms) =>
        (terms.Hints.Count, terms.Holds.Count);

    [Fact]
    public void DistributionRound_resumes_an_applying_round_after_a_restart()
    {
        var first = Backend(mode: QuotaDistributionModes.Rules);
        first.Applier.ThrowAt = 2;
        var interrupted = Assert.IsType<DistributionRound>(first.Rounds.Run(DistributionRoundService.ScheduleTrigger));
        Assert.Equal(DistributionRoundStatus.Applying, interrupted.Status);
        Assert.Equal(2, interrupted.ChosenMoves.Count(move => move.Result is not null));

        var restarted = Backend(mode: QuotaDistributionModes.Rules);
        _clock.Advance(TimeSpan.FromMinutes(1));
        restarted.Rounds.Reconcile();

        var round = Assert.Single(restarted.Store.ReadRounds());
        Assert.Equal(DistributionRoundStatus.Applied, round.Status);
        Assert.All(round.ChosenMoves, move => Assert.True(move.IsApplied));
        Assert.Equal(round.ChosenMoves.Count - 2, restarted.Applier.Applied.Count);
        Assert.Equal(2, restarted.Decisions.Read(round.DecisionRecordId!)!.Timeline.Count);
    }

    [Fact]
    public void DistributionRound_signals_raise_one_event_per_provider_window_and_hour()
    {
        var tail = QuotaDistributionPolicy.Decide(December(Start)).Windows;
        var first = QuotaDistributionRoundPolicy.Signals(tail, [], Start);
        var signal = Assert.Single(first);
        Assert.Equal(QuotaDistributionRoundPolicy.ResetHeadroom, signal.Type);
        Assert.Equal($"quota.reset-headroom|claude|{Account}|Weekly|2026-12-15T10", signal.Key);

        // The state flaps within the hour: the occurrence stays and no new key is raised.
        var normal = tail.Select(window => window with { State = "normal" }).ToArray();
        var flapped = QuotaDistributionRoundPolicy.Signals(normal, first, Start.AddMinutes(20));
        Assert.Equal(signal, Assert.Single(flapped));
        Assert.Equal(signal, Assert.Single(QuotaDistributionRoundPolicy.Signals(tail, flapped, Start.AddMinutes(40))));

        // After the hour a new state change raises a new occurrence; a restart in the same hour keeps the key.
        var later = Start.AddMinutes(70);
        Assert.Empty(QuotaDistributionRoundPolicy.Signals(normal, first, later));
        var near = tail.Select(window => window.Outlook.CliType == "codex" ? window with { State = "near-limit" } : window).ToArray();
        var both = QuotaDistributionRoundPolicy.Signals(near, [], later);
        Assert.Contains(both, item => item.Type == QuotaDistributionRoundPolicy.NearLimit && item.CliType == "codex");
        Assert.Equal(both.Select(item => item.Key), QuotaDistributionRoundPolicy.Signals(near, [], later.AddMinutes(30)).Select(item => item.Key));

        var fact = QuotaDistributionSignalSource.Fact(signal);
        Assert.Equal(OperatorDecisionTypes.QuotaResetHeadroom, fact.Type);
        Assert.Contains(OperatorDecisionTypes.QuotaNearLimit, OperatorDecisionTypes.All);
        Assert.NotEmpty(OperatorOperations.For(OperatorDecisionTypes.QuotaNearLimit));
    }

    private QuotaSnapshot Claude() => new()
    {
        CliType = "claude", SubscriptionKey = Account, Source = "host /status", FetchedAt = Now,
        Windows =
        [
            new QuotaWindow { Label = "Weekly", UsedPct = 95, ResetAt = Reset },
            new QuotaWindow { Label = "5h", UsedPct = 20, ResetAt = Start.AddHours(3) },
        ],
    };

    private QuotaSnapshot Codex() => new()
    {
        CliType = "codex", SubscriptionKey = CodexAccount, Source = "host /status", FetchedAt = Now,
        Windows = [new QuotaWindow { Label = "Weekly", UsedPct = 12, ResetAt = Start.AddHours(134) }],
    };

    private sealed class Inputs(Func<DistributionFacts> facts) : IDistributionRoundInputs
    {
        public int Collected { get; private set; }

        public IReadOnlyList<QuotaOutlookWindow> Windows(DateTime now) => facts().Windows;

        public DistributionRoundInput Collect(DateTime now)
        {
            Collected++;
            var current = facts();
            return new(current, current.Cards.ToDictionary(card => card.CardKey, _ => Project), Project);
        }
    }

    private sealed class RecordingApplier : IDistributionMoveApplier
    {
        public List<(string RoundId, string? RecordId, DistributionAction Action)> Applied { get; } = [];
        public List<string?> Undone { get; } = [];
        public string? FailUndo { get; set; }
        public int? ThrowAt { get; set; }

        public DistributionRoundMove Apply(DistributionRound round, DistributionRoundMove move)
        {
            if (ThrowAt == Applied.Count) throw new IOException("Simulated restart.");
            Applied.Add((round.Id, round.DecisionRecordId, move.Action));
            return move with { MoveId = $"{move.Action.Kind}:{move.Action.Subject}:{move.Action.StepId}", Result = DistributionRoundMove.AppliedResult };
        }

        public DistributionRoundMove Undo(DistributionRoundMove move, string actor)
        {
            Undone.Add(move.MoveId);
            return move with { Undo = move.MoveId == FailUndo ? DistributionRoundMove.FailedPrefix + "io-error" : "undone" };
        }
    }

    private sealed class Evidence(Func<QuotaReport> report) : IQuotaChangeEvidence
    {
        public T WithReport<T>(Func<QuotaReport, T> action) => action(report());
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
