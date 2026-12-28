using System.Text.Json;
using AgentStudio.Cli;
using AgentStudio.DecisionRecords;
using AgentStudio.Infrastructure.Persistence;
using AgentStudio.OrchestrationDecisions;
using AgentStudio.Projects;
using AgentStudio.Registry;
using AgentStudio.Security;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using AgentStudio.TeamMembers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentStudio.Tests;

/// <summary>
/// AGT-5247, QD-D1 option C and QD-D7 option A: in <c>team</c> mode a distribution round waits up to 10
/// minutes for the Quota steward's <c>distribution.plan</c>. The team decision coordinator rejects a move
/// id outside the round's allowed set, applies a valid plan in the member's order with its reasons, and
/// the round records the member's choice next to the rule-only plan. Without a proposal the round applies
/// the rule-only plan with <c>member-timeout</c>. Fixture: 15 December 2026, 10:00Z, Claude weekly at 95 %
/// with its reset at 12:00Z and Codex weekly at 12 %.
/// </summary>
public sealed class QuotaStewardTests : IDisposable
{
    private const string Project = "Tail Project";
    private static readonly DateTime Start = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Reset = new(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
    private static readonly string Account = ProviderAccountDigest.Create("claude", "steward-fixture");
    private static readonly string CodexAccount = ProviderAccountDigest.Create("codex", "steward-fixture");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "quota-steward-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(Start));
    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    private sealed record Fixture(DistributionRoundService Rounds, TeamDecisionCoordinator Coordinator,
        StudioDecisionStore Decisions, RecordingApplier Applier, ModelSelectionPolicyStore Policy);

    private Fixture Backend(string mode = QuotaDistributionModes.Team)
    {
        var watch = Path.Combine(_root, "cards");
        foreach (var state in TaskStates.All) Directory.CreateDirectory(Path.Combine(watch, state));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TaskRepository"] = _root,
            ["WatchPaths:0:Name"] = Project,
            ["WatchPaths:0:Path"] = watch,
            ["WatchPaths:0:RootPath"] = watch,
        }).Build();
        var projects = new ProjectSettingsService(NullLogger<ProjectSettingsService>.Instance, config);
        var policy = new ModelSelectionPolicyStore(config, projects, new LoggingModelSelectionLedger(
            NullLogger<LoggingModelSelectionLedger>.Instance, config, _clock, new ModelSelectionLedger(config, _clock)));
        policy.SetQuotaDistributionMode(mode);
        var decisions = new StudioDecisionStore(config, new ProjectRegistry(config, NullLogger<ProjectRegistry>.Instance));
        var applier = new RecordingApplier();
        var rounds = new DistributionRoundService(new CardMoveStore(config, new AtomicJsonFileWriter()), policy,
            new Inputs(() => December(Now)), applier, decisions, _clock, NullLogger<DistributionRoundService>.Instance);
        return new(rounds, new TeamDecisionCoordinator(decisions, null!, _clock, () => rounds), decisions, applier, policy);
    }

    private static DistributionRoute Card(string provider) =>
        new(new(provider, provider == "claude" ? "claude-sonnet-5-5" : "gpt-6.2-sol", "medium"),
            provider == "claude" ? Account : CodexAccount, 2, 2, "standard", 1);

    private static QuotaOutlookWindow Window(string provider, string label, double used, DateTime reset, double? projected,
        double? median, DateTime now) =>
        new(provider, provider == "claude" ? Account : CodexAccount, label, used, reset, (reset - now).TotalHours, 95, 85,
            95 - used, projected, null, null, "fresh", median);

    private static DistributionCard ReadyCard(string key, int age) =>
        new(key, TaskStates.Ready, false, Card("codex"), SelectionPinMode.Preference, null,
            new(key, "claude", ["fit.ui-chat"], "fixture", []), [new DistributionEquivalent(Card("claude"), true)],
            Start.AddHours(-age));

    /// <summary>Three Ready cards that fit Claude, which has points left before its 12:00Z reset.</summary>
    private static DistributionFacts December(DateTime now) => new(
        [Window("claude", "Weekly", 95, Reset, 95, 0.6, now), Window("claude", "5h", 20, Start.AddHours(3), 30, null, now),
         Window("codex", "Weekly", 12, Start.AddHours(134), 20, null, now)],
        [ReadyCard("TST-1", 4), ReadyCard("TST-2", 3), ReadyCard("TST-3", 2)], [], [], new(CardMoveService.MaxMoves), now);

    private static TeamMemberActivationV1 Steward(string state = TeamMemberStates.Active, string autonomy = TeamMemberAutonomy.Propose)
    {
        var descriptor = new TeamMemberCatalogue().Find(QuotaStewardRole.Id)!.Descriptor;
        var at = Start.AddDays(-2);
        return new TeamMemberActivationV1("tm-quota", TeamMemberSources.Catalogue, state, 1, descriptor.Revision,
            TeamMemberDescriptorDigest.Compute(descriptor), descriptor, new(null, null, null),
            descriptor.Attributes with { Autonomy = autonomy }, descriptor.Budget, descriptor.Scope,
            TeamMemberAutonomy.Grantable(descriptor, autonomy), at, "owner", at, null, null, [])
        {
            InstanceId = "tm-quota", RoleId = QuotaStewardRole.Id,
        };
    }

    private static TeamDistributionPlanProposal Plan(string roundId, params (string Id, string Reason)[] moves) =>
        new(roundId, moves.Select(move => (DistributionPlanMove?)new DistributionPlanMove(move.Id, move.Reason)).ToArray());

    [Fact]
    public void QuotaSteward_team_round_waits_for_the_member_and_records_the_rule_only_plan()
    {
        var backend = Backend();
        var round = backend.Rounds.Run("schedule")!;

        Assert.Equal(DistributionRoundStatus.AwaitingMember, round.Status);
        Assert.Equal(Start + TimeSpan.FromMinutes(10), round.MemberDeadline);
        Assert.Empty(backend.Applier.Applied);
        Assert.Equal(round.AllowedMoves.Count, round.RulePlan!.Count);
        Assert.Equal(round.AllowedMoves.Select((_, index) => $"m{index + 1}"), round.MoveNotes!.Select(note => note.MoveId));
        var card = round.MoveNotes!.First(note => note.Title is not null);
        Assert.Equal("claude", card.Fit);
        Assert.Equal(["fit.ui-chat"], card.FitRuleIds!);
        Assert.Equal(round.Id, backend.Rounds.AwaitingRound()?.Id);

        // No new round starts while this one waits, even after the 15-minute interval would have passed.
        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Null(backend.Rounds.Tick());
        Assert.Single(backend.Rounds.Rounds(10));
    }

    [Fact]
    public void QuotaSteward_proposal_with_a_move_id_outside_the_allowed_set_is_rejected()
    {
        var backend = Backend();
        var round = backend.Rounds.Run("schedule")!;
        var outside = $"m{round.AllowedMoves.Count + 1}";

        var result = backend.Coordinator.ProposeDistributionPlan(Steward(),
            Plan(round.Id, ("m1", "Claude resets at 12:00Z with points left."), (outside, "Not offered by the rules.")));

        Assert.Equal(QuotaDistributionRoundPolicy.MoveNotAllowed, result.Error);
        Assert.Equal([outside], result.RejectedIds);
        Assert.Empty(backend.Applier.Applied);
        var stored = backend.Rounds.Round(round.Id)!;
        Assert.Equal(DistributionRoundStatus.AwaitingMember, stored.Status);
        Assert.Null(stored.Member);
        var record = backend.Decisions.Read(stored.DecisionRecordId!)!;
        var rejected = Assert.Single(record.Timeline, step => step.Kind == "distribution-plan-rejected");
        Assert.Contains(outside, rejected.Reasons);
        // A replayed publication of the same plan records one rejection.
        backend.Coordinator.ProposeDistributionPlan(Steward(),
            Plan(round.Id, ("m1", "Claude resets at 12:00Z with points left."), (outside, "Not offered by the rules.")));
        Assert.Single(backend.Decisions.Read(stored.DecisionRecordId!)!.Timeline, step => step.Kind == "distribution-plan-rejected");

        // A plan for another round and a plan naming a move twice are rejected too.
        Assert.Equal(QuotaDistributionRoundPolicy.RoundMismatch, QuotaDistributionRoundPolicy.CheckMemberPlan(round.Id,
            round.AllowedMoves, "other-round", [new("m1", "Reason.")]).Refusal);
        Assert.Equal(QuotaDistributionRoundPolicy.MoveDuplicate, backend.Coordinator.ProposeDistributionPlan(Steward(),
            Plan(round.Id, ("m1", "First."), ("m1", "Again."))).Error);
        Assert.Equal(QuotaDistributionRoundPolicy.ReasonInvalid, backend.Coordinator.ProposeDistributionPlan(Steward(),
            Plan(round.Id, ("m1", "Two lines.\nSecond line."))).Error);
        Assert.Empty(backend.Applier.Applied);
    }

    [Fact]
    public void QuotaSteward_valid_proposal_is_applied_in_the_member_order_and_recorded_next_to_the_rule_only_plan()
    {
        var backend = Backend();
        var round = backend.Rounds.Run("schedule")!;
        Assert.True(round.AllowedMoves.Count >= 2);
        _clock.Advance(TimeSpan.FromMinutes(3));

        var result = backend.Coordinator.ProposeDistributionPlan(Steward(), Plan(round.Id,
            ("m2", "TST-2 fits Claude and uses its last points before the 12:00Z reset."),
            ("m1", "TST-1 waits longest and fits Claude too.")));

        Assert.Null(result.Error);
        var applied = result.Round!;
        Assert.Equal(DistributionRoundStatus.Applied, applied.Status);
        Assert.Equal("tm-quota", applied.Chooser);
        Assert.Equal([round.AllowedMoves[1], round.AllowedMoves[0]], backend.Applier.Applied.Select(item => item.Action));
        Assert.Equal(["m2", "m1"], applied.ChosenMoves.Select(move => move.AllowedId));
        Assert.All(applied.ChosenMoves, move => Assert.False(string.IsNullOrWhiteSpace(move.Reason)));
        Assert.Equal(round.RulePlan!.Select(move => move.Action), applied.RulePlan!.Select(move => move.Action));
        Assert.Null(applied.FallbackReason);

        var record = backend.Decisions.Read(applied.DecisionRecordId!)!;
        var member = Assert.Single(record.Timeline, step => step.Kind == "distribution-member-plan");
        Assert.Equal("tm-quota", Assert.Single(member.Deciders).Identity);
        Assert.Equal(round.AllowedMoves.Count, member.DistributionRound!.RulePlan!.Count);
        Assert.Equal(["TST-2 fits Claude and uses its last points before the 12:00Z reset.", "TST-1 waits longest and fits Claude too."],
            member.DistributionRound.ChosenMoves.Select(move => move.Reason));
        Assert.Contains(record.Timeline, step => step.Kind == "distribution-round-applied");

        // A replay of the accepted plan applies nothing twice.
        var replay = backend.Coordinator.ProposeDistributionPlan(Steward(), Plan(round.Id,
            ("m2", "TST-2 fits Claude and uses its last points before the 12:00Z reset."),
            ("m1", "TST-1 waits longest and fits Claude too.")));
        Assert.Null(replay.Error);
        Assert.Equal(2, backend.Applier.Applied.Count);
    }

    [Fact]
    public void QuotaSteward_missing_proposal_applies_the_rule_only_plan_after_10_minutes_with_member_timeout()
    {
        var backend = Backend();
        var round = backend.Rounds.Run("schedule")!;

        _clock.Advance(TimeSpan.FromMinutes(9));
        backend.Rounds.Tick();
        Assert.Equal(DistributionRoundStatus.AwaitingMember, backend.Rounds.Round(round.Id)!.Status);
        Assert.Empty(backend.Applier.Applied);

        _clock.Advance(TimeSpan.FromMinutes(1));
        backend.Rounds.Tick();
        var applied = backend.Rounds.Round(round.Id)!;
        Assert.Equal(DistributionRoundStatus.Applied, applied.Status);
        Assert.Equal(QuotaDistributionRoundPolicy.MemberTimeout, applied.FallbackReason);
        Assert.Equal(QuotaDistributionRoundPolicy.RulesDefaultChooser, applied.Chooser);
        Assert.Equal(round.RulePlan!.Select(move => move.Action), backend.Applier.Applied.Select(item => item.Action));
        var record = backend.Decisions.Read(applied.DecisionRecordId!)!;
        var timeout = Assert.Single(record.Timeline, step => step.Kind == "distribution-member-timeout");
        Assert.Equal(QuotaDistributionRoundPolicy.MemberTimeout, timeout.Choice);

        // A plan that arrives after the deadline is refused; the rule-only plan stays applied.
        Assert.Equal("round-not-awaiting-member", backend.Coordinator.ProposeDistributionPlan(Steward(),
            Plan(round.Id, ("m1", "Late."))).Error);
        Assert.Equal(round.RulePlan!.Count, backend.Applier.Applied.Count);
    }

    [Fact]
    public void QuotaSteward_only_an_active_granted_steward_applies_and_a_shadow_steward_only_records()
    {
        var backend = Backend();
        var round = backend.Rounds.Run("schedule")!;
        var plan = Plan(round.Id, ("m1", "Claude resets at 12:00Z with points left."));

        Assert.Equal(TeamDecisionCoordinator.DistributionPlanNotGranted,
            backend.Coordinator.ProposeDistributionPlan(Steward(autonomy: TeamMemberAutonomy.Observe), plan).Error);
        var other = Steward() with { RoleId = "cost-controller" };
        Assert.Equal(TeamDecisionCoordinator.DistributionPlanNotGranted, backend.Coordinator.ProposeDistributionPlan(other, plan).Error);

        Assert.Equal(TeamDecisionCoordinator.DistributionMemberShadow,
            backend.Coordinator.ProposeDistributionPlan(Steward(TeamMemberStates.Shadow), plan).Error);
        Assert.Empty(backend.Applier.Applied);
        var stored = backend.Rounds.Round(round.Id)!;
        Assert.Equal(DistributionRoundStatus.AwaitingMember, stored.Status);
        var shadow = Assert.Single(backend.Decisions.Read(stored.DecisionRecordId!)!.Timeline,
            step => step.Kind == "distribution-member-shadow-plan");
        Assert.True(Assert.Single(shadow.Deciders).Shadow);
        // An Active steward whose occurrence falls inside its shadow period only records, too.
        Assert.Equal(TeamDecisionCoordinator.DistributionMemberShadow,
            backend.Coordinator.ProposeDistributionPlan(Steward(), plan, shadowPeriod: true).Error);
        Assert.Empty(backend.Applier.Applied);
    }

    [Fact]
    public void QuotaSteward_leaving_team_mode_ends_a_waiting_round_without_applying()
    {
        var backend = Backend();
        var round = backend.Rounds.Run("schedule")!;
        backend.Policy.SetQuotaDistributionMode(QuotaDistributionModes.Shadow);

        Assert.Equal("round-not-awaiting-member", backend.Coordinator.ProposeDistributionPlan(Steward(),
            Plan(round.Id, ("m1", "Claude resets at 12:00Z with points left."))).Error);
        var ended = backend.Rounds.Round(round.Id)!;
        Assert.Equal((DistributionRoundStatus.Recorded, false, QuotaDistributionRoundPolicy.ModeChanged),
            (ended.Status, ended.Applies, ended.FallbackReason));
        Assert.Empty(backend.Applier.Applied);
        Assert.Contains(backend.Decisions.Read(ended.DecisionRecordId!)!.Timeline, step => step.Kind == "distribution-round-ended");
        Assert.Null(backend.Rounds.AwaitingRound());
    }

    [Fact]
    public void QuotaSteward_rules_mode_and_a_team_round_without_allowed_moves_apply_at_once()
    {
        var rules = Backend(QuotaDistributionModes.Rules).Rounds.Run("schedule")!;
        Assert.Equal(DistributionRoundStatus.Applied, rules.Status);
        Assert.Null(rules.MemberDeadline);
        Assert.Null(rules.RulePlan);

        var empty = new DistributionDecision([], [], [], []);
        var plan = QuotaDistributionRoundPolicy.Plan(QuotaDistributionModes.Team, empty);
        Assert.False(plan.AwaitMember);
        Assert.True(plan.Apply);
        var hold = new DistributionAction("hold", "TST-1", "quota-near-limit", Reset, December(Start).Windows[0]);
        Assert.True(QuotaDistributionRoundPolicy.Plan(QuotaDistributionModes.Team, new([], [hold], [], [hold])).AwaitMember);
        Assert.False(QuotaDistributionRoundPolicy.Due(null, Start, signalled: true, awaitingMember: true));
        Assert.True(QuotaDistributionRoundPolicy.MemberTimedOut(Start, Start));
        Assert.False(QuotaDistributionRoundPolicy.MemberTimedOut(null, Start));
    }

    [Fact]
    public void QuotaSteward_grounds_carry_the_round_within_the_lease_share_and_the_plan_parses_from_the_reply()
    {
        var backend = Backend();
        var round = backend.Rounds.Run("schedule")!;
        var ground = QuotaStewardRounds.Ground(round);

        Assert.Equal(round.Id, ground.RoundId);
        Assert.Equal(round.MemberDeadline, ground.DeadlineUtc);
        Assert.Equal(round.AllowedMoves.Count, ground.AllowedMoves.Count);
        Assert.Contains(ground.Windows, window => window is { Provider: "claude", Window: "Weekly", UsedPct: 95 });
        Assert.Contains(ground.AllowedMoves, move => move.Title is not null && move.Fit == "claude" && move.FitRuleIds is ["fit.ui-chat"]);
        Assert.Equal(ground.AllowedMoves.Select(move => move.MoveId), ground.RulePlan);

        // A round with many allowed moves is cut to the steward's share of the 12,000-token lease.
        var notes = Enumerable.Range(0, 200).Select(index => new DistributionMoveNote($"m{index + 1}", Project,
            new string('t', 200), "claude", ["fit.ui-chat"])).ToArray();
        var wide = round with
        {
            AllowedMoves = Enumerable.Repeat(round.AllowedMoves[0], 200).ToArray(), MoveNotes = notes,
            RulePlan = notes.Select(note => new DistributionRoundMove(round.AllowedMoves[0], Project, AllowedId: note.MoveId)).ToArray(),
        };
        var cut = QuotaStewardRounds.Ground(wide);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(cut, new JsonSerializerOptions(JsonSerializerDefaults.Web)))
            <= QuotaStewardRounds.MaxGroundBytes);
        Assert.Equal(200 - cut.AllowedMoves.Count, cut.OmittedMoves);
        Assert.True(cut.AllowedMoves.Count > 0);
        Assert.All(cut.AllowedMoves, move => Assert.Equal(80, move.Title!.Length));
        Assert.Equal(cut.AllowedMoves.Select(move => move.MoveId), cut.RulePlan);

        var reply = JsonSerializer.Deserialize<TeamMemberOccurrenceResponseV1>(
            $$$"""{"items":[],"distributionPlan":{"roundId":"{{{round.Id}}}","moves":[{"moveId":"m1","reason":"Use Claude before its reset."}]}}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
                UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
            })!;
        Assert.Null(QuotaStewardRounds.Validate(reply.DistributionPlan, ground));
        Assert.Equal("distribution-plan-not-granted", QuotaStewardRounds.Validate(reply.DistributionPlan, null));
        Assert.Equal("distribution-plan-invalid", QuotaStewardRounds.Validate(reply.DistributionPlan! with { RoundId = "other" }, ground));
        Assert.Null(QuotaStewardRounds.Validate(null, ground));
    }

    [Fact]
    [Trait("Category", "Guard")]
    public void QuotaSteward_descriptor_and_grants_validate_against_their_schemas()
    {
        var root = AgentStudio.TestSupport.RepositoryRoot.Find();
        var folder = Path.Combine(root, "backend", "Policies", "team-members");
        using var schema = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "docs", "app", "schemas", "team-member.schema.json")));
        var text = File.ReadAllText(Path.Combine(folder, "quota-steward.team-member.json"));
        using var document = JsonDocument.Parse(text);
        Assert.Empty(JsonSchemaSubsetValidator.Validate(schema.RootElement, document.RootElement));
        var descriptor = TeamMemberDescriptorJson.Parse(text);
        Assert.Empty(TeamMemberDescriptorValidator.Validate(descriptor));
        Assert.Equal(("operations", TeamMemberAutonomy.Propose, "P1D"),
            (descriptor.Aspect, descriptor.Attributes.Autonomy, descriptor.Cadence.Report));
        Assert.Equal([AgentStudio.Operator.OperatorDecisionTypes.QuotaResetHeadroom, AgentStudio.Operator.OperatorDecisionTypes.QuotaNearLimit],
            descriptor.Triggers);
        Assert.All(descriptor.Triggers, trigger => Assert.Contains(trigger, AgentStudio.Operator.OperatorDecisionTypes.All));
        Assert.NotNull(TeamMemberReportTemplates.Find(descriptor.Report.Template));
        foreach (var rule in new[] { "claimed attempts", "hard pins", "Owner routes", "one sentence" })
            Assert.Contains(rule, descriptor.Charter, StringComparison.Ordinal);

        using var grantsSchema = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "docs", "app", "schemas", "team-member-grants.schema.json")));
        using var grants = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "quota-steward.grants.v1.json")));
        Assert.Empty(JsonSchemaSubsetValidator.Validate(grantsSchema.RootElement, grants.RootElement));
        Assert.Equal(descriptor.Id, grants.RootElement.GetProperty("role").GetString());
        var entries = grants.RootElement.GetProperty("grants").EnumerateArray().ToArray();
        Assert.Equal(descriptor.Operations, entries.Select(grant => grant.GetProperty("operation").GetString()));
        Assert.All(entries, grant => Assert.Equal(OperatorOperationCatalog.Find(grant.GetProperty("operation").GetString())!.Tier.ToString(),
            grant.GetProperty("tier").GetString()));
        Assert.Equal(("T1", "T2"), (Tier(QuotaStewardRole.Apply), Tier(QuotaStewardRole.Escalate)));

        // A1 applies the round's allowed moves; the escalation stays with the Owner; A0 only observes.
        Assert.Contains(QuotaStewardRole.Apply, TeamMemberAutonomy.Grantable(descriptor, TeamMemberAutonomy.Propose));
        Assert.DoesNotContain(QuotaStewardRole.Escalate, TeamMemberAutonomy.Grantable(descriptor, TeamMemberAutonomy.Propose));
        Assert.DoesNotContain(QuotaStewardRole.Apply, TeamMemberAutonomy.Grantable(descriptor, TeamMemberAutonomy.Observe));
        var cost = new TeamMemberCatalogue().Find("cost-controller")!.Descriptor;
        Assert.Contains("operations must be distinct catalogued team member operations.",
            TeamMemberDescriptorValidator.Validate(cost with { Operations = [.. cost.Operations, QuotaStewardRole.Apply] }));

        string? Tier(string operation) => entries.Single(grant => grant.GetProperty("operation").GetString() == operation)
            .GetProperty("tier").GetString();
    }

    private sealed class Inputs(Func<DistributionFacts> facts) : IDistributionRoundInputs
    {
        public IReadOnlyList<QuotaOutlookWindow> Windows(DateTime now) => facts().Windows;

        public DistributionRoundInput Collect(DateTime now)
        {
            var current = facts();
            return new(current, current.Cards.ToDictionary(card => card.CardKey, _ => Project), Project,
                current.Cards.ToDictionary(card => card.CardKey, card => $"Move {card.CardKey} to the chat surface"));
        }
    }

    private sealed class RecordingApplier : IDistributionMoveApplier
    {
        public List<(string RoundId, DistributionAction Action)> Applied { get; } = [];

        public DistributionRoundMove Apply(DistributionRound round, DistributionRoundMove move)
        {
            Applied.Add((round.Id, move.Action));
            return move with { MoveId = $"{move.Action.Kind}:{move.Action.Subject}", Result = DistributionRoundMove.AppliedResult };
        }

        public DistributionRoundMove Undo(DistributionRoundMove move, string actor) => move with { Undo = "undone" };
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
