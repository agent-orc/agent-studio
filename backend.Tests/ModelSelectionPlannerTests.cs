using AgentStudio.Cli;
using AgentStudio.Pipeline;
using AgentStudio.Shared;
using AgentStudio.TaskServer.Contracts;
using Xunit;

namespace AgentStudio.Tests;

// clock-independent: the planner is pure and receives the fixed Now below.

/// <summary>
/// Rules of the shared <see cref="ModelSelectionPlanner"/> beyond the golden
/// matrix: hard pin and continuation (rules 1 and 2), the correctness floor of
/// a fallback (rule 7), the selection-ledger entry, the remote claim route
/// and the provider-rejection sibling lookup.
/// </summary>
public sealed class ModelSelectionPlannerTests
{
    private static readonly DateTime Now = new(2026, 11, 4, 12, 0, 0, DateTimeKind.Utc);
    private static readonly ModelRoutingPolicyRegistry Registry = new();

    [Theory]
    [InlineData(ModelIds.Gpt6Sol, "ultra", "ultra")]
    [InlineData(ModelIds.Gpt61Sol, "minimal", "low")]
    [InlineData(ModelIds.Gpt61Sol, null, "medium")]
    public void Fresh_preference_routes_upgrade_and_hard_pins_keep_their_route(
        string model, string? level, string upgradedLevel)
    {
        var request = Request() with
        {
            TaskKey = "AGT-4379",
            Pins = new SelectionPins(CliTypes.Codex, model, level),
            IsExplicitPin = true,
        };
        var facts = Facts(30) with { Routing = null, HostAccepts = (_, _) => true };
        var preferred = ModelSelectionPlanner.Plan(request, facts);
        Assert.Equal(new SelectionRoute(CliTypes.Codex, ModelIds.Gpt62Sol, upgradedLevel), preferred.Route);

        var hard = ModelSelectionPlanner.Plan(request with
        {
            Pins = request.Pins with { Mode = SelectionPinMode.Hard },
        }, facts);
        Assert.Equal(new SelectionRoute(CliTypes.Codex, model, level), hard.Route);

        var resumed = ModelSelectionPlanner.Plan(request with
        {
            Continuation = new(CliTypes.Codex, model, level),
        }, facts);
        Assert.Equal(new SelectionRoute(CliTypes.Codex, model, level), resumed.Route);
    }

    [Theory]
    [InlineData("steady", 65, false, SelectionOutcome.Wait)]
    [InlineData("useBy", 65, false, SelectionOutcome.Primary)]
    [InlineData("steady", 65, true, SelectionOutcome.Primary)]
    [InlineData("useBy", 65, true, SelectionOutcome.Primary)]
    [InlineData("steady", 96, true, SelectionOutcome.Wait)]
    [InlineData("useBy", 96, false, SelectionOutcome.Wait)]
    [InlineData("unpaced", 94, false, SelectionOutcome.Primary)]
    [InlineData("unpaced", 95, false, SelectionOutcome.Wait)]
    public void Pace_only_changes_first_run_projection(string mode, double used, bool resume, SelectionOutcome expected)
    {
        var request = Request() with { Continuation = resume ? new(CliTypes.Claude, ModelIds.ClaudeOpus5) : null };
        var facts = Facts(used) with { Routing = null, HostAccepts = (_, _) => true,
            PaceFor = (_, _) => mode == "useBy" ? new(mode, Now.AddDays(1)) : new(mode) };
        var result = ModelSelectionPlanner.Plan(request, facts);
        Assert.Equal(expected, result.Outcome);
        Assert.Equal(mode, result.Quota?.WindowPaces?["Weekly"].Mode);
    }

    [Fact]
    public void Ahead_of_use_by_wait_names_the_line_and_retries_at_the_crossing()
    {
        var result = ModelSelectionPlanner.Plan(Request(), Facts(80) with
        {
            Routing = null,
            PaceFor = (_, _) => new("useBy", Now.AddDays(1)),
        });
        Assert.Equal(SelectionOutcome.Wait, result.Outcome);
        Assert.Contains("80% used, 76% allowed now", result.Reason);
        Assert.Contains("use by 05 Nov 12:00 UTC", result.Reason);
        Assert.Contains("or when the pace is changed", result.Reason);
        Assert.Equal(result.Quota!.Projection!.FreeAt, result.RetryAt);
        Assert.InRange(result.RetryAt!.Value, Now.AddHours(5), Now.AddHours(6));
    }

    [Fact]
    public void Capped_primary_switches_to_the_profile_fallback_and_names_the_rule()
    {
        var result = ModelSelectionPlanner.Plan(Request(), Facts(claudeUsed: 97));

        Assert.Equal(SelectionOutcome.Fallback, result.Outcome);
        Assert.Equal(new SelectionRoute(CliTypes.Codex, ModelIds.Gpt56Sol, "high"), result.Route);
        Assert.Equal(new SelectionRoute(CliTypes.Claude, ModelIds.ClaudeOpus5, "high"), result.Primary);
        Assert.Equal(SelectionRules.QuotaCap, result.Rule);
        Assert.Equal("override", result.Equivalence?.Source);
        Assert.Equal(Now.AddDays(3), result.ReturnToPrimaryAt);
        Assert.Equal("Weekly", result.Quota?.Window);
        Assert.Equal(97, result.Quota?.UsedPct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Ordered_policy_fallback_skips_exhausted_or_rejected_provider_and_logs_chosen_route(bool rejected)
    {
        var request = Request();
        var facts = Facts(97) with
        {
            ConfiguredFallbacks =
            [
                new SelectionRoute(CliTypes.Codex, ModelIds.Gpt56Sol, "high"),
                new SelectionRoute(CliTypes.Gemini, ModelIds.Gemini25Pro, "high"),
            ],
            SnapshotFor = cli => cli == CliTypes.Codex && !rejected
                ? Snapshot(CliTypes.Codex, 99) : Snapshots(97)(cli),
            HostAcceptsFallback = rejected
                ? (cli, _) => cli != CliTypes.Codex
                : null,
        };

        var result = ModelSelectionPlanner.Plan(request, facts);
        var entry = SelectionLedgerEntry.For(request, result, "local-coding-launch", "ordered", Now);

        Assert.Equal(SelectionOutcome.Fallback, result.Outcome);
        Assert.Equal(new SelectionRoute(CliTypes.Gemini, ModelIds.Gemini25Pro, "high"), result.Route);
        Assert.Equal("policy", result.Equivalence?.Source);
        Assert.Contains("selected configured fallback 2 of 2", result.Reason);
        Assert.Equal(result.Route, entry?.To);
        Assert.Contains("selected configured fallback 2 of 2", entry?.Reason);
    }

    [Fact]
    public void Healthy_primary_launches_on_the_pin()
    {
        var result = ModelSelectionPlanner.Plan(Request(), Facts(claudeUsed: 30));

        Assert.Equal(SelectionOutcome.Primary, result.Outcome);
        Assert.Equal(SelectionRules.Pin, result.Rule);
        Assert.Equal(result.Primary, result.Route);
        Assert.Null(SelectionLedgerEntry.For(Request(), result, "local-coding-launch", "id", Now));
    }

    [Fact]
    public void TeamMember_waits_when_configured_fallback_has_no_same_class_proof()
    {
        var request = Request() with
        {
            Consumer = SelectionConsumers.TeamMember,
            Required = new SelectionRequirements(SameClassOnly: true),
        };
        var facts = Facts(97) with
        {
            ConfiguredFallbacks = [new SelectionRoute(CliTypes.Codex, ModelIds.Gpt56Sol, "high")],
        };

        var result = ModelSelectionPlanner.Plan(request, facts);

        Assert.Equal(SelectionOutcome.Wait, result.Outcome);
        Assert.Equal(request.Pins.Model, result.Route.Model);
    }

    [Fact]
    public void Hard_pin_waits_instead_of_switching()
    {
        var request = Request() with
        {
            Pins = new SelectionPins(CliTypes.Claude, ModelIds.ClaudeOpus5, "high", SelectionPinMode.Hard),
        };

        var result = ModelSelectionPlanner.Plan(request, Facts(claudeUsed: 97));

        Assert.Equal(SelectionOutcome.Wait, result.Outcome);
        Assert.Equal(SelectionRules.Pin, result.Rule);
        Assert.Equal(new SelectionRoute(CliTypes.Claude, ModelIds.ClaudeOpus5, "high"), result.Route);
        Assert.Equal(Now.AddDays(3), result.RetryAt);
        Assert.Null(result.Fallback);
        Assert.StartsWith("waiting: hard pin keeps claude/claude-opus-5", result.Reason);
    }

    [Fact]
    public void Preference_pin_switch_is_logged_while_hard_pin_waits_with_reason()
    {
        var preference = Request() with
        {
            Pins = new SelectionPins(CliTypes.Claude, ModelIds.ClaudeOpus5, "high",
                SelectionPinMode.Preference),
        };
        var hard = preference with { Pins = preference.Pins with { Mode = SelectionPinMode.Hard } };
        var switched = ModelSelectionPlanner.Plan(preference, Facts(claudeUsed: 97));
        var waiting = ModelSelectionPlanner.Plan(hard, Facts(claudeUsed: 97));
        var switchEntry = SelectionLedgerEntry.For(preference, switched, "local-coding-launch", "switch", Now);
        var waitEntry = SelectionLedgerEntry.For(hard, waiting, "local-coding-launch", "wait", Now);
        Assert.Equal(SelectionLedgerKinds.Switched, switchEntry?.Kind);
        Assert.Equal(SelectionRules.QuotaCap, switchEntry?.Rule);
        Assert.Equal(SelectionLedgerKinds.Waiting, waitEntry?.Kind);
        Assert.Contains("hard pin", waitEntry?.Reason);

        var operatorFacts = Facts(claudeUsed: 30) with
        {
            OperatorSwitch = new CliFallbackPreference(CliTypes.Claude, true, Now.AddMinutes(-5), Now.AddDays(2)),
        };
        var operatorSwitch = ModelSelectionPlanner.Plan(preference, operatorFacts);
        var hardHold = ModelSelectionPlanner.Plan(hard, operatorFacts);
        Assert.Equal(SelectionRules.OperatorSwitch, operatorSwitch.Rule);
        Assert.Equal(SelectionLedgerKinds.Switched,
            SelectionLedgerEntry.For(preference, operatorSwitch, "local-coding-launch", "operator", Now)?.Kind);
        Assert.Equal(SelectionOutcome.Wait, hardHold.Outcome);
        Assert.Contains("hard pin", hardHold.Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Same_session_continuation_keeps_the_session_provider(bool accountScoped)
    {
        var request = Request() with
        {
            Pins = new SelectionPins(CliTypes.Codex, ModelIds.Gpt6Sol, "high"),
            Continuation = new SelectionContinuation(CliTypes.Claude, ModelIds.ClaudeOpus5),
            AccountBindings = accountScoped ? [] : null,
        };

        var capped = ModelSelectionPlanner.Plan(request, Facts(claudeUsed: 97));
        var healthy = ModelSelectionPlanner.Plan(request, Facts(claudeUsed: 30));

        Assert.Equal(accountScoped ? SelectionOutcome.Wait : SelectionOutcome.Fallback, capped.Outcome);
        Assert.Equal(accountScoped ? CliTypes.Claude : CliTypes.Codex, capped.Route.CliType);
        Assert.Equal(SelectionOutcome.Primary, healthy.Outcome);
        Assert.Equal(new SelectionRoute(CliTypes.Claude, ModelIds.ClaudeOpus5, "high"), healthy.Route);
    }

    [Fact]
    public void Fallback_below_the_correctness_floor_waits_with_the_floor_rule()
    {
        var floor = Registry.Policy.Tiers.Single(tier => tier.Id == "sol-high");
        var floorReads = 0;
        var baseline = Facts(claudeUsed: 97);
        var routing = baseline.Routing!;
        var facts = baseline with
        {
            Tiers = Registry.Policy.Tiers,
            Routing = routing with { Profile = cli => routing.Profile(cli) is { } profile
                ? profile with { FallbackThinkingLevel = "medium" } : null },
            NormalizeModelId = ModelMetadataRegistry.NormalizeId,
            CorrectnessFloor = () => { floorReads++; return floor; },
        };

        var held = ModelSelectionPlanner.Plan(Request(), facts);
        var healthy = ModelSelectionPlanner.Plan(Request(), facts with { SnapshotFor = Snapshots(30) });

        Assert.Equal(SelectionOutcome.Wait, held.Outcome);
        Assert.Equal(SelectionRules.Floor, held.Rule);
        Assert.Equal(Now.AddDays(3), held.RetryAt);
        Assert.Equal(
            $"waiting: no host-accepted fallback clears this card's correctness floor; next reset {Now.AddDays(3):O}",
            held.Reason);
        Assert.Equal(SelectionOutcome.Primary, healthy.Outcome);
        Assert.Equal(1, floorReads);
    }

    [Fact]
    public void Ledger_entry_records_the_switch_with_scope_and_rule()
    {
        var request = Request() with { Project = "alpha", TaskKey = "AGT-1", Host = new SelectionHost("host-a") };
        var result = ModelSelectionPlanner.Plan(request, Facts(claudeUsed: 97));

        var entry = SelectionLedgerEntry.For(request, result, "remote-coding-claim", "event-1", Now);

        Assert.NotNull(entry);
        Assert.Equal(SelectionLedgerKinds.Switched, entry!.Kind);
        Assert.Equal(SelectionConsumers.Coding, entry.Consumer);
        Assert.Equal("host-a", entry.Host);
        Assert.Equal("alpha", entry.Project);
        Assert.Equal("AGT-1", entry.TaskKey);
        Assert.Equal(result.Primary, entry.From);
        Assert.Equal(result.Route, entry.To);
        Assert.Equal(SelectionRules.QuotaCap, entry.Rule);
        Assert.Equal(Now.AddDays(3), entry.ReturnToPrimaryAt);
    }

    [Fact]
    public void Legacy_admission_keeps_the_planner_receipt_id()
    {
        var selected = ModelSelectionPlanner.Plan(Request(), Facts(claudeUsed: 97))
            with { LedgerId = "selection-1" };
        Assert.Equal("selection-1", QuotaAdmissionPlan.From(selected).SelectionEventId);
    }

    [Theory]
    [InlineData(SelectionConsumers.ReviewAspect, true)]
    [InlineData(SelectionConsumers.ReviewDeep, true)]
    [InlineData(SelectionConsumers.ReviewGrade, true)]
    [InlineData(SelectionConsumers.ConceptFit, true)]
    [InlineData(SelectionConsumers.Coding, false)]
    [InlineData("one-shot:title", false)]
    public void Review_consumers_require_the_same_capability_class(string consumer, bool review)
        => Assert.Equal(review, SelectionConsumers.IsReview(consumer));

    [Fact]
    public void Claim_route_prefers_mechanical_then_operator_selection_then_provider_fallback()
    {
        var mechanical = new MechanicalFreshRunRoute(CliTypes.Codex, ModelIds.Gpt6Sol, "medium", "semantic-conflict");
        var fallback = new ProviderModelFallback(ModelIds.Gpt6Sol, ModelIds.Gpt56Sol, "capacity", CliTypes.Codex, "high");
        var intent = Intent(CliTypes.Claude, ModelIds.ClaudeOpus5, "xhigh", new ContinuationSelectionMask(Model: false, CliType: false, ThinkingLevel: true));

        Assert.Equal(
            new ClaimRouteSelection(CliTypes.Codex, ModelIds.Gpt6Sol, "medium", CleanContext: true, HasRoute: true),
            ModelSelectionPlanner.ClaimRoute(mechanical, intent, fallback));
        // An explicit thinking-only selection keeps the host model and never borrows the refusal route.
        Assert.Equal(
            new ClaimRouteSelection(CliTypes.Claude, null, "xhigh", CleanContext: false, HasRoute: true),
            ModelSelectionPlanner.ClaimRoute(null, intent, fallback));
        Assert.Equal(
            new ClaimRouteSelection(CliTypes.Codex, ModelIds.Gpt56Sol, "high", CleanContext: true, HasRoute: true),
            ModelSelectionPlanner.ClaimRoute(null, null, fallback));
        Assert.Equal(
            new ClaimRouteSelection(null, null, null, CleanContext: false, HasRoute: false),
            ModelSelectionPlanner.ClaimRoute(null, null, null));
    }

    [Fact]
    public void Rejection_sibling_uses_the_host_normalisation()
    {
        var rules = new[]
        {
            new ProviderModelFallback(ModelIds.Gpt6Sol, ModelIds.Gpt56Sol, "capacity", CliTypes.Codex, null),
        };

        Assert.Same(rules[0], ModelSelectionPlanner.RejectionSibling(
            rules, rule => (rule.CliType, rule.From), "CODEX", ModelIds.Gpt6Sol));
        Assert.Null(ModelSelectionPlanner.RejectionSibling(
            rules, rule => (rule.CliType, rule.From), CliTypes.Claude, ModelIds.Gpt6Sol));
        Assert.Equal(
            [ModelIds.Gpt6Sol, ModelIds.Gpt56Sol],
            ModelSelectionPlanner.SiblingChain(rules, rule => (rule.From, rule.To), ModelIds.Gpt6Sol));
    }

    [Fact]
    public void DisplayedProbeErrorReproducesTheLegacyWaitButAbsentQuotaDoesNot()
    {
        var old = Snapshot(CliTypes.Claude, 0) with
        {
            FetchedAt = Now.AddDays(-1),
            ProbeFailedAt = Now.AddDays(-1),
            Error = "A claude host quota probe failed.",
        };
        var facts = Facts(30) with
        {
            Routing = null,
            SnapshotFor = _ => old,
        };
        var legacy = ModelSelectionPlanner.Plan(Request(), facts);
        Assert.Equal(SelectionOutcome.Wait, legacy.Outcome);
        Assert.Equal(Now.AddMinutes(2), legacy.RetryAt);
        var retried = ModelSelectionPlanner.Plan(Request(), facts with { NowUtc = Now.AddMinutes(2) });
        Assert.Equal(Now.AddMinutes(4), retried.RetryAt);

        // The planner trusts its input. Admission must exclude display errors
        // before supplying snapshots; absent quota is not a provider outage.
        var withoutDisplayError = ModelSelectionPlanner.Plan(Request(), facts with { SnapshotFor = _ => null });
        Assert.Equal(SelectionOutcome.Primary, withoutDisplayError.Outcome);
        Assert.Null(withoutDisplayError.RetryAt);
    }

    [Fact]
    public void Host_below_the_56_cli_floor_runs_the_55_sibling_at_the_same_effort_and_clears_the_floor()
    {
        var request = Request() with { Pins = new SelectionPins(CliTypes.Claude, ModelIds.ClaudeOpus56, "high") };
        var floor = Registry.Policy.Tiers.Single(tier => tier.Id == "sol-high");
        var facts = Facts(30) with
        {
            HostAccepts = (_, model) => model != ModelIds.ClaudeOpus56,
            OlderReleaseSibling = Registry.OlderReleaseSibling,
            Tiers = Registry.Policy.Tiers,
            CorrectnessFloor = () => floor,
        };

        var result = ModelSelectionPlanner.Plan(request, facts);

        Assert.Equal(SelectionOutcome.Fallback, result.Outcome);
        Assert.Equal(new SelectionRoute(CliTypes.Claude, ModelIds.ClaudeOpus55, "high"), result.Route);
        Assert.Equal(new SelectionRoute(CliTypes.Claude, ModelIds.ClaudeOpus56, "high"), result.Primary);
        Assert.Equal(SelectionRules.HostCapability, result.Rule);
        Assert.Equal("host-cli-release", result.Fallback?.Reason);

        var hard = ModelSelectionPlanner.Plan(request with { Pins = request.Pins with { Mode = SelectionPinMode.Hard } }, facts);
        Assert.False(hard.ShouldLaunch);

        var accepted = ModelSelectionPlanner.Plan(request, facts with { HostAccepts = (_, _) => true });
        Assert.Equal(new SelectionRoute(CliTypes.Claude, ModelIds.ClaudeOpus56, "high"), accepted.Route);

        var siblingRejected = ModelSelectionPlanner.Plan(request, facts with
        {
            HostAccepts = (cli, model) => cli != CliTypes.Claude || model is not (ModelIds.ClaudeOpus56 or ModelIds.ClaudeOpus55),
        });
        Assert.NotEqual(ModelIds.ClaudeOpus55, siblingRejected.Route.Model);
    }

    private static SelectionRequest Request() => new()
    {
        Consumer = SelectionConsumers.Coding,
        Pins = new SelectionPins(CliTypes.Claude, ModelIds.ClaudeOpus5, "high"),
    };

    private static SelectionFacts Facts(double claudeUsed) => new()
    {
        NowUtc = Now,
        Caps = new FixedCaps(),
        SnapshotFor = Snapshots(claudeUsed),
        Routing = new SelectionRoutingFacts(
            cli => cli == CliTypes.Claude
                ? new CliModelRouteProfile
                {
                    CliType = CliTypes.Claude,
                    FallbackCliType = CliTypes.Codex,
                    FallbackModel = ModelIds.Gpt56Sol,
                    FallbackThinkingLevel = "high",
                }
                : null,
            null,
            (_, _) => []),
    };

    private static Func<string?, QuotaSnapshot?> Snapshots(double claudeUsed) => cli => cli switch
    {
        CliTypes.Claude => Snapshot(CliTypes.Claude, claudeUsed),
        CliTypes.Codex => Snapshot(CliTypes.Codex, 10),
        _ => null,
    };

    private static QuotaSnapshot Snapshot(string cli, double used) => new()
    {
        CliType = cli,
        FetchedAt = Now,
        Windows = [new QuotaWindow { Label = "Weekly", UsedPct = used, ResetAt = Now.AddDays(3) }],
    };

    private static ContinuationIntentProjection Intent(
        string cli, string model, string thinking, ContinuationSelectionMask selection)
        => new(
            new ContinuationIntentReceipt(
                "intent-1", "PROJ-1", "task-1", 1, 2, 1, 1, 1, "operator", "steer", Now, "policy-1",
                ExplicitSelection: true),
            "pending", "continue", model, cli, thinking, "continue", null, null, null, selection);

    private sealed class FixedCaps : IQuotaCapTable
    {
        public int GetCap(string cliType, string windowLabel) => QuotaCapDefaults.CapPct;
    }
}
